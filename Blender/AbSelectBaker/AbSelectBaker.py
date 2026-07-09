# -*- coding: utf-8 -*-
"""
AbSelectBaker - Bake Transfer With Cage

対応Blenderバージョン:
- 5.1.1

使い方:
1. AbSelectBaker フォルダを Zip 化して Blender に D&D インストール
2. ベイク元Aを選択
3. ベイク先Bを最後に選択してアクティブにする
4. 3D View の Sidebar > Tool > AbSelectBaker から実行

内部動作:
- A/B が同一マテリアルを共有している場合、B側マテリアルを複製して分離
- B に UV が無ければ UVMap を自動作成し Smart UV Project を実行
- ベイク時のみ A を B の位置へ一時移動し、終了後に元へ戻す
- B を複製してケージを生成し、Shrink/Fatten で膨張
- ベイク画像名が重複する場合は .001, .002... を自動付与して新規作成
- ベイク後、画像を pack し Base Color に割り当て
- 必要ならビューポート左上に進捗テキストを表示
"""
import bpy
import blf


bl_info = {
    "name": "Bake Transfer With Cage",
    "author": "deathponta",
    "version": (1, 1, 9),
    "blender": (5, 1, 1),
    "location": "View3D > Sidebar > Tool > AbSelectBaker",
    "description": "Bake appearance from source mesh to target mesh using cage, while temporarily aligning positions.",
    "category": "Object",
}


VIEWPORT_PROGRESS_HANDLE = None
VIEWPORT_PROGRESS_TEXT = ""


def draw_viewport_progress():
    if not VIEWPORT_PROGRESS_TEXT:
        return

    font_id = 0
    blf.position(font_id, 20, 60, 0)
    blf.size(font_id, 16)
    blf.draw(font_id, VIEWPORT_PROGRESS_TEXT)


def tag_view3d_redraw(context):
    screen = getattr(context, "screen", None)
    if screen is None:
        return

    for area in screen.areas:
        if area.type == 'VIEW_3D':
            area.tag_redraw()


def enable_viewport_progress(context):
    global VIEWPORT_PROGRESS_HANDLE
    if VIEWPORT_PROGRESS_HANDLE is None:
        VIEWPORT_PROGRESS_HANDLE = bpy.types.SpaceView3D.draw_handler_add(
            draw_viewport_progress,
            (),
            'WINDOW',
            'POST_PIXEL',
        )
    tag_view3d_redraw(context)


def update_viewport_progress(context, message):
    global VIEWPORT_PROGRESS_TEXT
    VIEWPORT_PROGRESS_TEXT = message
    tag_view3d_redraw(context)


def disable_viewport_progress(context):
    global VIEWPORT_PROGRESS_HANDLE
    global VIEWPORT_PROGRESS_TEXT

    VIEWPORT_PROGRESS_TEXT = ""
    if VIEWPORT_PROGRESS_HANDLE is not None:
        bpy.types.SpaceView3D.draw_handler_remove(VIEWPORT_PROGRESS_HANDLE, 'WINDOW')
        VIEWPORT_PROGRESS_HANDLE = None
    tag_view3d_redraw(context)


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
    context.scene.render.engine = 'CYCLES'


def capture_render_bake_settings(scene):
    bake = scene.render.bake
    return {
        "engine": scene.render.engine,
        "use_selected_to_active": bake.use_selected_to_active,
        "use_cage": bake.use_cage,
        "margin": bake.margin,
        "target": bake.target,
        "use_pass_direct": bake.use_pass_direct,
        "use_pass_indirect": bake.use_pass_indirect,
        "use_pass_color": bake.use_pass_color,
        "cage_object": bake.cage_object,
    }


def restore_render_bake_settings(scene, backup):
    bake = scene.render.bake
    scene.render.engine = backup["engine"]
    bake.use_selected_to_active = backup["use_selected_to_active"]
    bake.use_cage = backup["use_cage"]
    bake.margin = backup["margin"]
    bake.target = backup["target"]
    bake.use_pass_direct = backup["use_pass_direct"]
    bake.use_pass_indirect = backup["use_pass_indirect"]
    bake.use_pass_color = backup["use_pass_color"]
    bake.cage_object = backup["cage_object"]


def get_unique_image_name(base_name):
    if bpy.data.images.get(base_name) is None:
        return base_name

    index = 1
    while True:
        candidate = f"{base_name}.{index:03d}"
        if bpy.data.images.get(candidate) is None:
            return candidate
        index += 1


def get_or_create_image(target_obj, image_name="BakedTexture", width=2048, height=2048):
    if target_obj.active_material is None:
        mat = bpy.data.materials.new(name="BakeMaterial")
        mat.use_nodes = True
        target_obj.active_material = mat
    else:
        mat = target_obj.active_material
        mat.use_nodes = True

    if mat.node_tree is None:
        mat.use_nodes = True

    nodes = mat.node_tree.nodes

    unique_image_name = get_unique_image_name(image_name)
    image = bpy.data.images.new(unique_image_name, width=width, height=height, alpha=True)

    image_node = nodes.get("BakeTargetImage")
    if image_node is None or image_node.type != 'TEX_IMAGE':
        image_node = nodes.new(type='ShaderNodeTexImage')
        image_node.name = "BakeTargetImage"

    image_node.image = image
    nodes.active = image_node
    image_node.select = True

    for node in nodes:
        if node != image_node:
            node.select = False

    return image, image_node


def separate_shared_materials(source_obj, target_obj):
    """
    source と target で同じ Material を参照している場合、
    target 側だけ複製マテリアルへ差し替える。
    """
    source_mats = {slot.material for slot in source_obj.material_slots if slot.material is not None}
    separated_count = 0

    for idx, slot in enumerate(target_obj.material_slots):
        mat = slot.material
        if mat is None:
            continue
        if mat in source_mats:
            target_obj.data.materials[idx] = mat.copy()
            separated_count += 1

    return separated_count


def assign_baked_image_to_base_color(target_obj, image_node):
    mat = target_obj.active_material
    if mat is None or not mat.use_nodes or mat.node_tree is None:
        return

    nodes = mat.node_tree.nodes
    links = mat.node_tree.links

    # 優先: Material Output の Surface に繋がる Principled BSDF
    principled = None
    out = next((n for n in nodes if n.type == 'OUTPUT_MATERIAL' and n.is_active_output), None)
    if out and out.inputs.get("Surface") and out.inputs["Surface"].is_linked:
        from_node = out.inputs["Surface"].links[0].from_node
        if from_node and from_node.type == 'BSDF_PRINCIPLED':
            principled = from_node

    if principled is None:
        principled = next((n for n in nodes if n.type == 'BSDF_PRINCIPLED'), None)

    if principled is None:
        principled = nodes.new(type='ShaderNodeBsdfPrincipled')
        principled.location = (image_node.location.x + 280, image_node.location.y)

    base_color_input = principled.inputs.get("Base Color")
    if base_color_input is None:
        return

    # 既存リンクを外してベイク画像を接続
    for link in list(base_color_input.links):
        links.remove(link)
    links.new(image_node.outputs["Color"], base_color_input)


def create_cage_object(context, target_obj, cage_offset=0.03):
    bpy.ops.object.select_all(action='DESELECT')
    target_obj.select_set(True)
    context.view_layer.objects.active = target_obj

    bpy.ops.object.duplicate()
    cage_obj = context.active_object
    cage_obj.name = f"{target_obj.name}_CAGE"

    # ケージはビューポートで見やすいワイヤー表示にする
    cage_obj.display_type = 'WIRE'
    cage_obj.hide_render = True

    # Edit Mode で法線方向に膨張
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
        snap=False,
    )
    bpy.ops.object.mode_set(mode='OBJECT')

    return cage_obj


def set_bake_settings(scene, margin=16):
    bake = scene.render.bake
    bake.use_selected_to_active = True
    bake.use_cage = True
    bake.margin = margin
    bake.target = 'IMAGE_TEXTURES'

    # Diffuse の Color のみ書き出す
    bake.use_pass_direct = False
    bake.use_pass_indirect = False
    bake.use_pass_color = True


def safe_select_for_bake(context, source_obj, target_obj):
    bpy.ops.object.select_all(action='DESELECT')
    source_obj.select_set(True)
    target_obj.select_set(True)
    context.view_layer.objects.active = target_obj


def ensure_target_uv_map(context, target_obj):
    """UVが無い場合に自動生成し、簡易展開まで行う。"""
    if target_obj.data.uv_layers:
        return

    target_obj.data.uv_layers.new(name="UVMap")

    prev_active = context.view_layer.objects.active
    prev_selected = list(context.selected_objects)
    prev_mode = context.object.mode if context.object else 'OBJECT'

    try:
        bpy.ops.object.mode_set(mode='OBJECT')
    except Exception:
        prev_mode = 'OBJECT'

    try:
        bpy.ops.object.select_all(action='DESELECT')
        target_obj.select_set(True)
        context.view_layer.objects.active = target_obj

        bpy.ops.object.mode_set(mode='EDIT')
        bpy.ops.mesh.select_all(action='SELECT')
        bpy.ops.uv.smart_project(
            angle_limit=66.0,
            island_margin=0.03,
            area_weight=0.0,
            correct_aspect=True,
            scale_to_bounds=False,
        )
        bpy.ops.object.mode_set(mode='OBJECT')
    finally:
        bpy.ops.object.select_all(action='DESELECT')
        for obj in prev_selected:
            if obj and obj.name in bpy.data.objects:
                obj.select_set(True)
        if prev_active and prev_active.name in bpy.data.objects:
            context.view_layer.objects.active = prev_active
        if prev_mode != 'OBJECT' and context.object:
            try:
                bpy.ops.object.mode_set(mode=prev_mode)
            except Exception:
                pass


def assign_cage_object_compat(scene, cage_obj):
    """Blender のバージョン差分に対応して cage_object を設定する。"""
    bake = scene.render.bake
    try:
        # 新しいAPI想定: Object参照
        bake.cage_object = cage_obj
        return
    except TypeError:
        pass

    # 旧API想定: 文字列名
    bake.cage_object = cage_obj.name


def report_progress(operator, context, wm, step_index, step_total, message):
    text = f"[{step_index}/{step_total}] {message}"
    print(f"[AbSelectBaker] {text}")
    operator.report({'INFO'}, text)
    wm.progress_update(step_index)
    if operator.show_viewport_progress:
        update_viewport_progress(context, text)


class OBJECT_OT_bake_transfer_with_cage(bpy.types.Operator):
    bl_idname = "object.bake_transfer_with_cage"
    bl_label = "Bake Transfer With Cage"
    bl_description = "Bake appearance from selected source mesh to active target mesh using cage"
    bl_options = {'REGISTER', 'UNDO'}

    image_name: bpy.props.StringProperty(
        name="Image Name",
        default="BakedTexture",
    )

    image_width: bpy.props.IntProperty(
        name="Width",
        default=2048,
        min=64,
        max=16384,
    )

    image_height: bpy.props.IntProperty(
        name="Height",
        default=2048,
        min=64,
        max=16384,
    )

    cage_offset: bpy.props.FloatProperty(
        name="Cage Offset",
        default=0.03,
        min=0.0001,
        max=10.0,
    )

    margin: bpy.props.IntProperty(
        name="Margin",
        default=16,
        min=0,
        max=128,
    )

    keep_cage: bpy.props.BoolProperty(
        name="Keep Cage Object",
        default=False,
    )

    show_viewport_progress: bpy.props.BoolProperty(
        name="Show Viewport Progress",
        description="3D View 左上に進捗テキストを表示する",
        default=True,
    )

    def execute(self, context):
        source_obj, target_obj = get_selected_meshes(context)
        if source_obj is None or target_obj is None:
            self.report(
                {'ERROR'},
                "メッシュを2つ選択し、転送先をアクティブにしてください。",
            )
            return {'CANCELLED'}

        wm = context.window_manager
        step_total = 11
        current_step = "初期化"
        progress_started = False

        scene = context.scene
        backup_settings = capture_render_bake_settings(scene)

        # 元の位置を保存
        source_loc = source_obj.location.copy()
        target_loc = target_obj.location.copy()

        # source を target 位置へ一時移動するための差分
        align_delta = target_loc - source_loc

        image = None
        cage_obj = None

        try:
            wm.progress_begin(0, step_total)
            progress_started = True
            if self.show_viewport_progress:
                enable_viewport_progress(context)

            current_step = "事前条件確認"
            report_progress(self, context, wm, 1, step_total, current_step)

            current_step = "共有マテリアル分離"
            separated_count = separate_shared_materials(source_obj, target_obj)
            report_progress(self, context, wm, 2, step_total, f"{current_step} ({separated_count}スロット)")

            current_step = "UV確認・自動生成"
            ensure_target_uv_map(context, target_obj)
            report_progress(self, context, wm, 3, step_total, current_step)

            current_step = "Objectモードに切替"
            if context.object and context.object.mode != 'OBJECT':
                bpy.ops.object.mode_set(mode='OBJECT')
            report_progress(self, context, wm, 4, step_total, current_step)

            current_step = "レンダーエンジンを Cycles に設定"
            ensure_cycles(context)
            report_progress(self, context, wm, 5, step_total, current_step)

            # source -> target 位置へ移動
            current_step = "ベイク元をベイク先位置へ一時移動"
            source_obj.location = source_obj.location + align_delta
            report_progress(self, context, wm, 6, step_total, current_step)

            # ベイク先画像を準備
            current_step = "ベイク先画像ノードを準備"
            image, image_node = get_or_create_image(
                target_obj,
                image_name=self.image_name,
                width=self.image_width,
                height=self.image_height,
            )
            report_progress(self, context, wm, 7, step_total, current_step)

            # target 位置でケージ作成
            current_step = "ケージオブジェクトを作成"
            cage_obj = create_cage_object(context, target_obj, self.cage_offset)
            report_progress(self, context, wm, 8, step_total, current_step)

            # Bake 設定
            current_step = "Bake 設定を適用"
            set_bake_settings(scene, margin=self.margin)
            assign_cage_object_compat(scene, cage_obj)
            report_progress(self, context, wm, 9, step_total, current_step)

            # 選択状態を source -> target(active) に整える
            current_step = "選択状態をベイク用に調整"
            safe_select_for_bake(context, source_obj, target_obj)
            report_progress(self, context, wm, 10, step_total, current_step)

            # ベイク実行
            current_step = "ベイク実行"
            bpy.ops.object.bake(type='DIFFUSE')
            image.pack()
            report_progress(self, context, wm, 11, step_total, f"{current_step} + 画像を pack")

            # ベイク画像を Base Color に割り当て
            assign_baked_image_to_base_color(target_obj, image_node)

        except Exception as e:
            self.report({'ERROR'}, f"ベイク失敗（{current_step}）: {str(e)}")
            return {'CANCELLED'}

        finally:
            # 位置復元
            source_obj.location = source_loc
            target_obj.location = target_loc

            if cage_obj is not None:
                cage_obj.location = target_loc.copy()
                if not self.keep_cage:
                    bpy.data.objects.remove(cage_obj, do_unlink=True)

            # シーン設定を必ず復元
            restore_render_bake_settings(scene, backup_settings)
            if progress_started:
                wm.progress_end()
            if self.show_viewport_progress:
                disable_viewport_progress(context)

        self.report({'INFO'}, f"ベイク完了: {image.name if image else 'image'}")
        return {'FINISHED'}

    def invoke(self, context, event):
        return context.window_manager.invoke_props_dialog(self)


def menu_func(self, context):
    self.layout.operator(OBJECT_OT_bake_transfer_with_cage.bl_idname)


class VIEW3D_PT_ab_select_baker(bpy.types.Panel):
    bl_label = "AbSelectBaker"
    bl_idname = "VIEW3D_PT_ab_select_baker"
    bl_space_type = 'VIEW_3D'
    bl_region_type = 'UI'
    bl_category = "Tool"

    def draw(self, context):
        layout = self.layout
        source_obj, target_obj = get_selected_meshes(context)

        if source_obj is not None and target_obj is not None:
            col = layout.column(align=True)
            col.label(text=f"Source: {source_obj.name}")
            col.label(text=f"Target: {target_obj.name}")
        else:
            layout.label(text="Select 2 meshes.")
            layout.label(text="Active object is target.")

        layout.operator(
            OBJECT_OT_bake_transfer_with_cage.bl_idname,
            text="Bake Transfer With Cage",
            icon='RENDER_STILL',
        )


classes = (
    OBJECT_OT_bake_transfer_with_cage,
    VIEW3D_PT_ab_select_baker,
)


def register():
    # Run Script 再実行時の二重追加を回避
    try:
        bpy.types.VIEW3D_MT_object.remove(menu_func)
    except Exception:
        pass

    existing_cls = getattr(bpy.types, "OBJECT_OT_bake_transfer_with_cage", None)
    if existing_cls is not None and existing_cls is not OBJECT_OT_bake_transfer_with_cage:
        try:
            bpy.utils.unregister_class(existing_cls)
        except Exception:
            pass

    for cls in classes:
        try:
            bpy.utils.unregister_class(cls)
        except Exception:
            pass
        bpy.utils.register_class(cls)

    bpy.types.VIEW3D_MT_object.append(menu_func)


def unregister():
    try:
        bpy.types.VIEW3D_MT_object.remove(menu_func)
    except Exception:
        pass
    for cls in reversed(classes):
        try:
            bpy.utils.unregister_class(cls)
        except Exception:
            pass


def autorun_from_text_editor():
    """Text Editor の Run Script 実行直後にオペレーターを起動する。"""
    op = bpy.ops.object.bake_transfer_with_cage
    if op.poll():
        op('INVOKE_DEFAULT')
    else:
        print("[AbSelectBaker] 実行コンテキストが不足しているため自動起動できません。3D View で実行してください。")


if __name__ == "__main__":
    register()
    # Run Script 実行時に自動でダイアログを開く
    bpy.app.timers.register(autorun_from_text_editor, first_interval=0.05)

