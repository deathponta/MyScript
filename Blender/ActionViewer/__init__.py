# SPDX-License-Identifier: GPL-3.0-or-later
"""Action Viewer: Action の一覧から、クリックした物をその尺でループ再生する。"""
import bpy

from . import preview


def find_action(uid):
    return next((a for a in bpy.data.actions if a.session_uid == uid), None)


def is_playing(context):
    return any(w.screen.is_animation_playing for w in context.window_manager.windows)


class ACTIONVIEWER_OT_play(bpy.types.Operator):
    bl_idname = "action_viewer.play"
    bl_label = "Play Action"
    bl_description = "Fit the timeline to this action and loop it. Click again to pause"
    bl_options = {'UNDO'}

    uid: bpy.props.IntProperty(options={'HIDDEN', 'SKIP_SAVE'})

    @classmethod
    def description(cls, _context, properties):
        action = find_action(properties.uid)
        return f"{action.name}\n{cls.bl_description}" if action else cls.bl_description

    def execute(self, context):
        action = find_action(self.uid)
        if action is None:
            self.report({'ERROR'}, "Action no longer exists")
            return {'CANCELLED'}

        state = context.scene.action_viewer
        if state.current == action and is_playing(context):
            bpy.ops.screen.animation_cancel(restore_frame=False)
            return {'FINISHED'}

        targets = preview.start(context, action)
        if not targets:
            if is_playing(context):
                bpy.ops.screen.animation_cancel(restore_frame=False)
            self.report(
                {'WARNING'},
                f"No object matches '{action.name}'. Select the object or set Target",
            )
            # 直前のプレビューは解除済みなので、undo に積むため FINISHED を返す。
            return {'FINISHED'}

        first, last = preview.action_range(action)
        if last > first and not is_playing(context):
            bpy.ops.screen.animation_play()
        self.report({'INFO'}, f"{action.name} ({first}-{last}) -> {', '.join(targets)}")
        return {'FINISHED'}


class ACTIONVIEWER_OT_restore(bpy.types.Operator):
    bl_idname = "action_viewer.restore"
    bl_label = "Restore Original"
    bl_description = "Stop and bring back the actions, pose and frame range from before the preview"
    bl_options = {'UNDO'}

    @classmethod
    def poll(cls, context):
        return context.scene.action_viewer.previewing

    def execute(self, context):
        if is_playing(context):
            bpy.ops.screen.animation_cancel(restore_frame=False)
        preview.stop(context.scene)
        return {'FINISHED'}


class ACTIONVIEWER_PT_panel(bpy.types.Panel):
    bl_label = "Action Viewer"
    bl_idname = "ACTIONVIEWER_PT_panel"
    bl_space_type = 'VIEW_3D'
    bl_region_type = 'UI'
    bl_category = "Tool"

    def draw(self, context):
        layout = self.layout
        state = context.scene.action_viewer
        playing = is_playing(context)

        layout.prop(state, "target")
        layout.prop(state, "search", text="", icon='VIEWZOOM')

        needle = state.search.lower()
        actions = [a for a in bpy.data.actions if a.slots and needle in a.name.lower()]
        if not actions:
            layout.label(text="No actions", icon='INFO')

        column = layout.column(align=True)
        for action in actions:
            current = state.previewing and state.current == action
            first, last = preview.action_range(action)
            split = column.split(factor=0.72, align=True)
            split.operator(
                "action_viewer.play",
                text=action.name,
                translate=False,
                icon='PAUSE' if current and playing else 'PLAY',
                depress=current,
            ).uid = action.session_uid
            split.label(text=f"{first}-{last}")

        layout.operator("action_viewer.restore", icon='LOOP_BACK')


classes = (
    preview.ActionViewerSavedID,
    preview.ActionViewerState,
    ACTIONVIEWER_OT_play,
    ACTIONVIEWER_OT_restore,
    ACTIONVIEWER_PT_panel,
)


def register():
    for cls in classes:
        bpy.utils.register_class(cls)
    bpy.types.Scene.action_viewer = bpy.props.PointerProperty(type=preview.ActionViewerState)


def unregister():
    del bpy.types.Scene.action_viewer
    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)
