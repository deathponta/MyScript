# -*- coding: utf-8 -*-
"""
Bake Camera Markers to Single Camera

Blender add-on that bakes timeline camera marker switching into one animated
camera. Optional viewport render output is provided only as a secondary helper.
"""
import bpy


bl_info = {
    "name": "Bake Camera Markers to Single Camera",
    "author": "OpenAI / deathponta",
    "version": (1, 1, 0),
    "blender": (5, 1, 1),
    "location": "View3D > Sidebar > Tool > Bake Camera Markers",
    "description": "Bake timeline camera marker switching into one animated camera.",
    "category": "Animation",
}


CAMERA_DATA_PATHS = (
    "lens",
    "sensor_width",
    "sensor_height",
    "sensor_fit",
    "shift_x",
    "shift_y",
    "clip_start",
    "clip_end",
    "display_size",
    "dof.use_dof",
    "dof.focus_distance",
    "dof.aperture_fstop",
)


def get_camera_markers(scene):
    markers = [marker for marker in scene.timeline_markers if marker.camera is not None]
    markers.sort(key=lambda marker: marker.frame)
    return markers


def validate_camera_markers(scene):
    markers = get_camera_markers(scene)
    if not markers:
        return None, "No timeline markers with bound cameras were found."
    return markers, None


def set_nested_attr(owner, data_path, value):
    target = owner
    parts = data_path.split(".")
    for part in parts[:-1]:
        target = getattr(target, part)
    setattr(target, parts[-1], value)


def get_nested_attr(owner, data_path):
    target = owner
    for part in data_path.split("."):
        target = getattr(target, part)
    return target


def keyframe_insert_safe(owner, data_path, frame):
    try:
        owner.keyframe_insert(data_path=data_path, frame=frame)
        return True
    except TypeError:
        return False
    except RuntimeError:
        return False


def copy_camera_data(source_camera, target_camera):
    for data_path in CAMERA_DATA_PATHS:
        set_nested_attr(target_camera, data_path, get_nested_attr(source_camera, data_path))


def keyframe_camera_data(camera_data, frame):
    for data_path in CAMERA_DATA_PATHS:
        keyframe_insert_safe(camera_data, data_path, frame)


def keyframe_camera_transform(camera_obj, frame):
    camera_obj.keyframe_insert(data_path="location", frame=frame)
    camera_obj.keyframe_insert(data_path="rotation_euler", frame=frame)
    camera_obj.keyframe_insert(data_path="scale", frame=frame)


def make_baked_camera(context, camera_name):
    camera_data = bpy.data.cameras.new(camera_name)
    camera_obj = bpy.data.objects.new(camera_name, camera_data)
    context.scene.collection.objects.link(camera_obj)
    return camera_obj


def get_camera_marker_bindings(scene):
    return [(marker, marker.camera) for marker in scene.timeline_markers if marker.camera is not None]


def set_camera_marker_bindings(bindings, camera):
    for marker, _original_camera in bindings:
        marker.camera = camera


def restore_camera_marker_bindings(bindings):
    for marker, original_camera in bindings:
        marker.camera = original_camera


def run_rendered_viewport_animation(context, camera):
    scene_shading = getattr(getattr(context.scene, "display", None), "shading", None)
    previous_shading_type = None
    marker_bindings = get_camera_marker_bindings(context.scene)

    if scene_shading is not None and hasattr(scene_shading, "type"):
        previous_shading_type = scene_shading.type
        scene_shading.type = 'RENDERED'

    try:
        context.scene.camera = camera
        set_camera_marker_bindings(marker_bindings, camera)
        bpy.ops.render.opengl(animation=True, view_context=False)
    finally:
        restore_camera_marker_bindings(marker_bindings)
        if scene_shading is not None and previous_shading_type is not None:
            scene_shading.type = previous_shading_type


def bake_camera_markers_to_single_camera(operator, context, baked_camera, frame_start, frame_end):
    scene = context.scene
    last_camera = None

    for frame in range(frame_start, frame_end + 1):
        scene.frame_set(frame)
        depsgraph = context.evaluated_depsgraph_get()

        # Let Blender resolve timeline camera markers, then copy the actual
        # camera used by the scene for this frame.
        source_obj = scene.camera
        if source_obj is None:
            raise RuntimeError(f"scene.camera is not set at frame {frame}.")

        source_eval = source_obj.evaluated_get(depsgraph)
        source_data = source_eval.data

        baked_camera.matrix_world = source_eval.matrix_world.copy()
        copy_camera_data(source_data, baked_camera.data)

        keyframe_camera_transform(baked_camera, frame)
        keyframe_camera_data(baked_camera.data, frame)

        if source_obj != last_camera:
            operator.report({'INFO'}, f"Frame {frame}: {source_obj.name}")
            last_camera = source_obj


class BCMSC_OT_bake_camera_markers(bpy.types.Operator):
    bl_idname = "bcmsc.bake_camera_markers"
    bl_label = "Bake Camera Markers"
    bl_description = "Bake timeline camera marker switching into one animated camera"
    bl_options = {'REGISTER', 'UNDO'}

    def execute(self, context):
        scene = context.scene
        frame_start = int(scene.frame_start)
        frame_end = int(scene.frame_end)

        if frame_end < frame_start:
            self.report({'ERROR'}, "scene.frame_end is before scene.frame_start.")
            return {'CANCELLED'}

        _markers, error_message = validate_camera_markers(scene)
        if error_message:
            self.report({'ERROR'}, error_message)
            return {'CANCELLED'}

        original_frame = scene.frame_current
        original_camera = scene.camera
        baked_camera = None

        try:
            baked_camera = make_baked_camera(context, scene.bcmsc_camera_name)
            bake_camera_markers_to_single_camera(
                self,
                context,
                baked_camera,
                frame_start,
                frame_end,
            )

            if scene.bcmsc_set_scene_camera or scene.bcmsc_run_viewport_render:
                scene.camera = baked_camera

            scene.frame_set(original_frame)
            if scene.bcmsc_set_scene_camera or scene.bcmsc_run_viewport_render:
                scene.camera = baked_camera

            if scene.bcmsc_run_viewport_render:
                run_rendered_viewport_animation(context, baked_camera)

        except Exception as exc:
            scene.frame_set(original_frame)
            if not scene.bcmsc_set_scene_camera:
                scene.camera = original_camera
            self.report({'ERROR'}, f"Bake Camera Markers failed: {exc}")
            return {'CANCELLED'}

        scene.frame_set(original_frame)
        if not scene.bcmsc_set_scene_camera:
            scene.camera = original_camera
        else:
            scene.camera = baked_camera

        self.report(
            {'INFO'},
            f"Baked camera created: {baked_camera.name} ({frame_start}-{frame_end})",
        )
        return {'FINISHED'}


class BCMSC_PT_bake_camera_markers(bpy.types.Panel):
    bl_label = "Bake Camera Markers"
    bl_idname = "BCMSC_PT_bake_camera_markers"
    bl_space_type = 'VIEW_3D'
    bl_region_type = 'UI'
    bl_category = "Tool"

    def draw(self, context):
        layout = self.layout
        scene = context.scene

        layout.prop(scene, "bcmsc_camera_name")
        layout.prop(scene, "bcmsc_set_scene_camera")
        layout.prop(scene, "bcmsc_run_viewport_render")
        layout.operator(
            BCMSC_OT_bake_camera_markers.bl_idname,
            text="Bake Camera Markers",
            icon='CAMERA_DATA',
        )


classes = (
    BCMSC_OT_bake_camera_markers,
    BCMSC_PT_bake_camera_markers,
)


def register():
    for cls in classes:
        bpy.utils.register_class(cls)

    bpy.types.Scene.bcmsc_camera_name = bpy.props.StringProperty(
        name="Baked Camera Name",
        default="Baked_Camera_Markers",
    )
    bpy.types.Scene.bcmsc_set_scene_camera = bpy.props.BoolProperty(
        name="Set Scene Camera",
        description="Set scene.camera to the generated baked camera after execution",
        default=True,
    )
    bpy.types.Scene.bcmsc_run_viewport_render = bpy.props.BoolProperty(
        name="Run Viewport Render",
        description="Optional: run Rendered Viewport Animation after camera marker baking",
        default=False,
    )


def unregister():
    del bpy.types.Scene.bcmsc_run_viewport_render
    del bpy.types.Scene.bcmsc_set_scene_camera
    del bpy.types.Scene.bcmsc_camera_name

    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)


if __name__ == "__main__":
    register()
