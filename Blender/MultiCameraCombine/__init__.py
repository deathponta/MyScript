# -*- coding: utf-8 -*-
"""
MultiCameraCombine

Blender add-on that bakes timeline camera cuts into a single camera for
Viewport Render Animation playblast output.
"""
import bpy


bl_info = {
    "name": "Multi Camera Combine",
    "author": "OpenAI / deathponta",
    "version": (1, 0, 0),
    "blender": (5, 1, 1),
    "location": "View3D > Sidebar > Tool > Multi Camera Combine",
    "description": "Bake bound timeline camera cuts into one camera and run viewport playblast.",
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


def get_active_marker_for_frame(markers, frame):
    active_marker = None
    for marker in markers:
        if marker.frame > frame:
            break
        active_marker = marker
    return active_marker


def validate_camera_markers(scene, frame_start, frame_end):
    markers = get_camera_markers(scene)
    if not markers:
        return None, "No timeline markers with bound cameras were found."

    if get_active_marker_for_frame(markers, frame_start) is None:
        return None, (
            f"No active camera marker exists at frame_start ({frame_start}). "
            "Add a bound camera marker at or before frame_start."
        )

    if get_active_marker_for_frame(markers, frame_end) is None:
        return None, f"No active camera marker exists at frame_end ({frame_end})."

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


def make_combined_camera(context, camera_name):
    camera_data = bpy.data.cameras.new(camera_name)
    camera_obj = bpy.data.objects.new(camera_name, camera_data)
    context.scene.collection.objects.link(camera_obj)
    return camera_obj


def bake_cameras_to_single_camera(operator, context, combined_camera, markers, frame_start, frame_end):
    scene = context.scene
    last_camera = None

    for frame in range(frame_start, frame_end + 1):
        marker = get_active_marker_for_frame(markers, frame)
        if marker is None or marker.camera is None:
            raise RuntimeError(f"No active camera exists at frame {frame}.")

        scene.frame_set(frame)
        depsgraph = context.evaluated_depsgraph_get()

        source_obj = marker.camera
        source_eval = source_obj.evaluated_get(depsgraph)
        source_data = source_eval.data

        combined_camera.matrix_world = source_eval.matrix_world.copy()
        copy_camera_data(source_data, combined_camera.data)

        keyframe_camera_transform(combined_camera, frame)
        keyframe_camera_data(combined_camera.data, frame)

        if source_obj != last_camera:
            operator.report({'INFO'}, f"Frame {frame}: {source_obj.name}")
            last_camera = source_obj


class MCC_OT_combine_cameras_and_playblast(bpy.types.Operator):
    bl_idname = "mcc.combine_cameras_and_playblast"
    bl_label = "Combine Cameras and Playblast"
    bl_description = "Bake timeline-bound cameras into one camera, then run viewport playblast"
    bl_options = {'REGISTER', 'UNDO'}

    def execute(self, context):
        scene = context.scene
        frame_start = int(scene.frame_start)
        frame_end = int(scene.frame_end)

        if frame_end < frame_start:
            self.report({'ERROR'}, "scene.frame_end is before scene.frame_start.")
            return {'CANCELLED'}

        markers, error_message = validate_camera_markers(scene, frame_start, frame_end)
        if error_message:
            self.report({'ERROR'}, error_message)
            return {'CANCELLED'}

        original_frame = scene.frame_current
        original_camera = scene.camera
        combined_camera = None

        try:
            combined_camera = make_combined_camera(context, scene.mcc_camera_name)
            bake_cameras_to_single_camera(
                self,
                context,
                combined_camera,
                markers,
                frame_start,
                frame_end,
            )

            if scene.mcc_set_scene_camera or scene.mcc_run_playblast:
                scene.camera = combined_camera

            scene.frame_set(original_frame)

            if scene.mcc_run_playblast:
                bpy.ops.render.opengl(animation=True, view_context=False)

        except Exception as exc:
            scene.frame_set(original_frame)
            if not scene.mcc_set_scene_camera:
                scene.camera = original_camera
            self.report({'ERROR'}, f"Multi Camera Combine failed: {exc}")
            return {'CANCELLED'}

        scene.frame_set(original_frame)
        if not scene.mcc_set_scene_camera:
            scene.camera = original_camera

        self.report(
            {'INFO'},
            f"Combined camera created: {combined_camera.name} ({frame_start}-{frame_end})",
        )
        return {'FINISHED'}


class MCC_PT_multi_camera_combine(bpy.types.Panel):
    bl_label = "Multi Camera Combine"
    bl_idname = "MCC_PT_multi_camera_combine"
    bl_space_type = 'VIEW_3D'
    bl_region_type = 'UI'
    bl_category = "Tool"

    def draw(self, context):
        layout = self.layout
        scene = context.scene

        layout.prop(scene, "mcc_camera_name")
        layout.prop(scene, "mcc_set_scene_camera")
        layout.prop(scene, "mcc_run_playblast")
        layout.operator(
            MCC_OT_combine_cameras_and_playblast.bl_idname,
            text="Combine Cameras and Playblast",
            icon='RENDER_ANIMATION',
        )


classes = (
    MCC_OT_combine_cameras_and_playblast,
    MCC_PT_multi_camera_combine,
)


def register():
    for cls in classes:
        bpy.utils.register_class(cls)

    bpy.types.Scene.mcc_camera_name = bpy.props.StringProperty(
        name="Camera Name",
        default="Combined_Playblast_Camera",
    )
    bpy.types.Scene.mcc_set_scene_camera = bpy.props.BoolProperty(
        name="Set Scene Camera",
        description="Set scene.camera to the generated combined camera after execution",
        default=True,
    )
    bpy.types.Scene.mcc_run_playblast = bpy.props.BoolProperty(
        name="Run Playblast",
        description="Run Viewport Render Animation after camera combining",
        default=True,
    )


def unregister():
    del bpy.types.Scene.mcc_run_playblast
    del bpy.types.Scene.mcc_set_scene_camera
    del bpy.types.Scene.mcc_camera_name

    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)


if __name__ == "__main__":
    register()
