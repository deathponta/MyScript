import bpy
from mathutils import Vector


bl_info = {
    "name": "Bake Transfer With Cage",
    "author": "OpenAI",
    "version": (1, 0, 0),
    "blender": (5, 1, 0),
    "location": "Search Menu (F3) > Bake Transfer With Cage",
    "description": "Bake appearance from source mesh to target mesh using cage, while temporarily aligning positions.",
    "category": "Object",
}


def get_selected_meshes(context):
    meshes = [obj for obj in context.selected_objects if obj.type == 'MESH']
    active = context.active_object
    if active not in meshes:
        return None, None
    if len(meshes) != 2:
        return None, None

    target = active
    source = meshes[0] if meshes[1] == target else meshes[1]
    return source, target


def ensure_cycles(context):
    scene = context.scene
    scene.render.engine = 'CYCLES'


def get_or_create_image(target_obj, image_name="BakedTexture", width=2048, height=2048):
    mat = None

    if target_obj.active_material is None:
        mat = bpy.data.materials.new(name="BakeMaterial")
        mat.use_nodes = True
        target_obj.active_material = mat
    else:
        mat = target_obj.active_material
        mat.use_nodes = True

    nodes = mat.node_tree.nodes

    image = bpy.data.images.get(image_name)
    if image is None:
        image = bpy.data.images.new(image_name, width=width, height=height, alpha=True)

    image_node = nodes.new(type='ShaderNodeTexImage')
    image_node.name = "BakeTargetImage"
    image_node.image = image
    nodes.active = image_node
    image_node.select = True

    for node in nodes:
        if node != image_node:
            node.select = False

    return image, image_node


def create_cage_object(context, target_obj, cage_offset=0.03):
    bpy.ops.object.select_all(action='DESELECT')
    target_obj.select_set(True)
    context.view_layer.objects.active = target_obj

    bpy.ops.object.duplicate()
    cage_obj = context.active_object
    cage_obj.name = f"{target_obj.name}_CAGE"

    # 見た目管理用
    cage_obj.display_type = 'WIRE'
    cage_obj.hide_render = True

    # Edit Modeで膨張
    bpy.ops.object.mode_set(mode='EDIT')
    bpy.ops.mesh.select_all(action='SELECT')
    bpy.ops.transform.shrink_fatten(
        value=cage_offset,
        use_even_offset=False,
        mirror=True,
        use_proportional_edit=False,
        proportional_edit_falloff='SMOOTH',
        proportional_size=1.0,
        use_proportional_connected=False,
        use_proportional_projected=False,
        snap=False
    )
    bpy.ops.object.mode_set(mode='OBJECT')

    return cage_obj


def set_bake_settings(scene, margin=16):
    bake = scene.render.bake
    bake.use_selected_to_active = True
    bake.use_cage = True
    bake.margin = margin
    bake.target = 'IMAGE_TEXTURES'

    # DiffuseでColorのみ
    bake.use_pass_direct = False
    bake.use_pass_indirect = False
    bake.use_pass_color = True


def safe_select_for_bake(context, source_obj, target_obj):
    bpy.ops.object.select_all(action='DESELECT')
    source_obj.select_set(True)
    target_obj.select_set(True)
    context.view_layer.objects.active = target_obj


class OBJECT_OT_bake_transfer_with_cage(bpy.types.Operator):
    bl_idname = "object.bake_transfer_with_cage"
    bl_label = "Bake Transfer With Cage"
    bl_description = "Bake appearance from selected source mesh to active target mesh using cage"
    bl_options = {'REGISTER', 'UNDO'}

    image_name: bpy.props.StringProperty(
        name="Image Name",
        default="BakedTexture"
    )

    image_width: bpy.props.IntProperty(
        name="Width",
        default=2048,
        min=64,
        max=16384
    )

    image_height: bpy.props.IntProperty(
        name="Height",
        default=2048,
        min=64,
        max=16384
    )

    cage_offset: bpy.props.FloatProperty(
        name="Cage Offset",
        default=0.03,
        min=0.0001,
        max=10.0
    )

    margin: bpy.props.IntProperty(
        name="Margin",
        default=16,
        min=0,
        max=128
    )

    keep_cage: bpy.props.BoolProperty(
        name="Keep Cage Object",
        default=False
    )

    def execute(self, context):
        source_obj, target_obj = get_selected_meshes(context)
        if source_obj is None or target_obj is None:
            self.report({'ERROR'}, "メッシュを2つ選択し、最後に選んだ対象をアクティブにしてください。")
            return {'CANCELLED'}

        if context.object and context.object.mode != 'OBJECT':
            bpy.ops.object.mode_set(mode='OBJECT')

        ensure_cycles(context)
        scene = context.scene

        # 元位置保存
        source_loc = source_obj.location.copy()
        target_loc = target_obj.location.copy()

        # 基準位置: targetにsourceを合わせる
        align_delta = target_loc - source_loc

        image = None
        cage_obj = None

        try:
            # source を target に内部移動
            source_obj.location = source_obj.location + align_delta

            # 画像準備
            image, _ = get_or_create_image(
                target_obj,
                image_name=self.image_name,
                width=self.image_width,
                height=self.image_height
            )

            # Cage作成（target基準）
            cage_obj = create_cage_object(context, target_obj, self.cage_offset)

            # Bake設定
            set_bake_settings(scene, margin=self.margin)

            scene.render.bake.cage_object = cage_obj.name

            # 選択状態
            safe_select_for_bake(context, source_obj, target_obj)

            # ベイク実行
            bpy.ops.object.bake(type='DIFFUSE')

            image.pack()

        except Exception as e:
            self.report({'ERROR'}, f"ベイク失敗: {str(e)}")
            return {'CANCELLED'}

        finally:
            # 元位置復帰
            source_obj.location = source_loc
            target_obj.location = target_loc

            if cage_obj is not None:
                cage_obj.location = target_loc.copy()

                if not self.keep_cage:
                    bpy.data.objects.remove(cage_obj, do_unlink=True)

        self.report({'INFO'}, f"ベイク完了: {image.name if image else 'image'}")
        return {'FINISHED'}

    def invoke(self, context, event):
        return context.window_manager.invoke_props_dialog(self)


def menu_func(self, context):
    self.layout.operator(OBJECT_OT_bake_transfer_with_cage.bl_idname)


classes = (
    OBJECT_OT_bake_transfer_with_cage,
)


def register():
    for cls in classes:
        bpy.utils.register_class(cls)
    bpy.types.VIEW3D_MT_object.append(menu_func)


def unregister():
    bpy.types.VIEW3D_MT_object.remove(menu_func)
    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)


if __name__ == "__main__":
    register()