# SPDX-License-Identifier: GPL-3.0-or-later
"""Action を割り当てる相手の決定と、プレビュー前の状態の保存・復元。"""
import json
import math
import re

import bpy

CUSTOM_PROP = re.compile(r'^(.*)\["((?:[^"\\]|\\.)*)"\]$')
FRAME_PROPS = (
    "frame_start", "frame_end", "use_preview_range",
    "frame_preview_start", "frame_preview_end", "playback_loop_mode",
)


class ActionViewerSavedID(bpy.types.PropertyGroup):
    # マテリアル等の node_tree は埋め込み ID で直接指せない。持ち主を指して印を付ける。
    owner: bpy.props.PointerProperty(type=bpy.types.ID)
    is_node_tree: bpy.props.BoolProperty()
    had_animation_data: bpy.props.BoolProperty()
    action: bpy.props.PointerProperty(type=bpy.types.Action)
    slot: bpy.props.StringProperty()
    use_nla: bpy.props.BoolProperty()
    values: bpy.props.StringProperty()

    def resolve(self):
        return self.owner.node_tree if self.owner and self.is_node_tree else self.owner


class ActionViewerState(bpy.types.PropertyGroup):
    target: bpy.props.PointerProperty(
        type=bpy.types.Object,
        name="Target",
        description="Play on this object. Leave empty to find the object automatically",
    )
    search: bpy.props.StringProperty(
        name="Search", description="Filter actions by name", options={'TEXTEDIT_UPDATE'},
    )
    previewing: bpy.props.BoolProperty()
    current: bpy.props.PointerProperty(type=bpy.types.Action)
    saved_ids: bpy.props.CollectionProperty(type=ActionViewerSavedID)
    saved_frames: bpy.props.StringProperty()


def action_range(action):
    first, last = action.frame_range
    return math.floor(first), math.ceil(last)


def channels(action, slot):
    """slot が動かす (data_path, array_index) の集合。"""
    found = set()
    for layer in action.layers:
        for strip in layer.strips:
            bag = strip.channelbag(slot)
            if bag:
                found.update((fc.data_path, fc.array_index) for fc in bag.fcurves)
    return found


# --- 割り当てる相手を探す ---

def object_ids(obj):
    """(アニメーションを持てる ID, 持ち主の ID, node_tree か) を返す。"""
    owners = [obj]
    if obj.data:
        owners.append(obj.data)
        if getattr(obj.data, "shape_keys", None):
            owners.append(obj.data.shape_keys)
    owners += [s.material for s in obj.material_slots if s.material]
    for owner in owners:
        yield owner, owner, False
        if isinstance(owner, (bpy.types.Material, bpy.types.Light)) and owner.node_tree:
            yield owner.node_tree, owner, True


def scene_ids(scene, target):
    found = {}
    for obj in ([target] if target else scene.objects):
        for entry in object_ids(obj):
            found.setdefault(entry[0], entry)
    if scene.world and not target:
        found[scene.world] = (scene.world, scene.world, False)
        if scene.world.node_tree:
            found[scene.world.node_tree] = (scene.world.node_tree, scene.world, True)
    return [e for e in found.values() if e[1].is_editable]


def match_score(id_, paths):
    """ボーン名等の固有名を含むパスが解決できた割合。固有名が無ければ None。"""
    specific = {p for p, _ in paths if '["' in p}
    if not specific:
        return None
    return sum(read(id_, p, 0) is not None for p in specific) / len(specific)


def uses(id_, action, slot):
    data = id_.animation_data
    if not data:
        return False
    if data.action == action and data.action_slot == slot:
        return True
    return any(
        s.action == action and s.action_slot == slot
        for t in data.nla_tracks for s in t.strips
    )


def find_targets(context, action, slot, entries, explicit):
    entries = [
        e for e in entries if slot.target_id_type in {'UNSPECIFIED', e[0].id_type}
    ]
    users = [e for e in entries if uses(e[0], action, slot)]
    if users:
        return users

    paths = channels(action, slot)
    if not paths:
        return []
    chosen = set()
    for obj in context.selected_objects:
        chosen.update(e[0] for e in object_ids(obj))

    ranked = []
    for entry in entries:
        id_ = entry[0]
        picked = explicit or id_ in chosen
        named = id_.name == slot.name_display
        score = match_score(id_, paths)
        if score is None:
            # location 等はどのオブジェクトにも合う。名指しか選択中の時だけ許す。
            resolves = all(read(id_, p, i) is not None for p, i in paths)
            score = 1.0 if resolves and (picked or named) else 0.0
        if score >= 0.5 or (score > 0 and (picked or named)):
            ranked.append(((picked, named, score), entry))
    if not ranked:
        return []
    return [max(ranked, key=lambda r: r[0])[1]]


# --- 値の読み書き ---

def read(id_, path, index):
    try:
        value = id_.path_resolve(path)
    except ValueError:
        return None
    if isinstance(value, (bool, int, float, str)):
        return value
    try:
        return value[index]
    except (TypeError, IndexError, KeyError):
        return None


def write(id_, path, index, value):
    custom = CUSTOM_PROP.match(path)
    if custom:
        prefix, name = custom[1], bpy.utils.unescape_identifier(custom[2])
    else:
        prefix, _, name = path.rpartition('.')
    try:
        owner = id_.path_resolve(prefix) if prefix else id_
        old = owner[name] if custom else getattr(owner, name)
        if not isinstance(old, (bool, int, float, str)):
            old[index] = value
        elif custom:
            owner[name] = value
        else:
            setattr(owner, name, value)
    except (AttributeError, IndexError, KeyError, TypeError, ValueError) as exc:
        print(f"Action Viewer: cannot write {id_.name}.{path}[{index}]: {exc}")


def rest_value(id_, path, index):
    """ボーンとシェイプキーの初期値。それ以外は None。"""
    if CUSTOM_PROP.match(path):
        return None
    prefix, _, name = path.rpartition('.')
    if path.startswith('key_blocks["') and name == "value":
        return 0.0
    if path.startswith('pose.bones["') and "constraints[" not in path:
        prop = id_.path_resolve(prefix).bl_rna.properties.get(name)
        if prop and getattr(prop, "is_array", False):
            return prop.default_array[index]
    return None


# --- プレビュー ---

def apply(state, entry, action, slot):
    id_, owner, is_node_tree = entry
    saved = state.saved_ids.add()
    saved.owner = owner
    saved.is_node_tree = is_node_tree
    data = id_.animation_data
    saved.had_animation_data = data is not None
    old_paths = set()
    if data:
        # tweak mode 中は action を差し替えられない。
        data.use_tweak_mode = False
        saved.action = data.action
        saved.slot = data.action_slot.identifier if data.action_slot else ""
        saved.use_nla = data.use_nla
        if data.action and data.action_slot:
            old_paths |= channels(data.action, data.action_slot)
        if data.use_nla:
            for track in data.nla_tracks:
                for strip in track.strips:
                    if strip.action and strip.action_slot:
                        old_paths |= channels(strip.action, strip.action_slot)
    else:
        data = id_.animation_data_create()

    new_paths = channels(action, slot)
    values = [(p, i, read(id_, p, i)) for p, i in sorted(old_paths | new_paths)]
    values = [v for v in values if v[2] is not None]
    saved.values = json.dumps(values)

    data.use_nla = False
    data.action = action
    data.action_slot = slot

    # 前の Action だけが動かしていたボーンのポーズが残ると、混ざって見える。
    for path, index, _ in values:
        if (path, index) not in new_paths:
            rest = rest_value(id_, path, index)
            if rest is not None:
                write(id_, path, index, rest)
    id_.update_tag()


def restore_ids(state):
    for saved in state.saved_ids:
        id_ = saved.resolve()
        data = id_.animation_data if id_ else None
        # プレビュー中にユーザーが Action を替えていたら、その選択を残す。
        if not data or data.action != state.current:
            continue
        if saved.had_animation_data:
            data.action = saved.action
            if saved.action and saved.slot in saved.action.slots:
                data.action_slot = saved.action.slots[saved.slot]
            data.use_nla = saved.use_nla
        else:
            id_.animation_data_clear()
        for path, index, value in json.loads(saved.values):
            write(id_, path, index, value)
        id_.update_tag()
    state.saved_ids.clear()


def start(context, action):
    """action を再生できる状態にし、割り当てた ID の名前を返す。"""
    scene = context.scene
    state = scene.action_viewer
    restore_ids(state)

    entries = scene_ids(scene, state.target)
    plan = {}
    for slot in action.slots:
        for entry in find_targets(context, action, slot, entries, bool(state.target)):
            plan.setdefault(entry[0], (entry, slot))
    if not plan:
        stop(scene)
        return []

    if not state.previewing:
        frames = {name: getattr(scene, name) for name in FRAME_PROPS}
        frames["frame_current"] = scene.frame_current
        state.saved_frames = json.dumps(frames)
        state.previewing = True
    state.current = action
    for entry, slot in plan.values():
        apply(state, entry, action, slot)

    first, last = action_range(action)
    # シーンの範囲は負のフレームを持てない。その時だけプレビュー範囲を使う。
    scene.use_preview_range = first < 0
    if first < 0:
        scene.frame_preview_start = first
        scene.frame_preview_end = last
    else:
        scene.frame_start = first
        scene.frame_end = last
    scene.playback_loop_mode = 'INFINITE'
    scene.frame_set(first)
    return [entry[1].name for entry, _ in plan.values()]


def stop(scene):
    state = scene.action_viewer
    restore_ids(state)
    state.current = None
    if state.previewing:
        frames = json.loads(state.saved_frames)
        state.previewing = False
        current = frames.pop("frame_current")
        # start > end になる代入は相手側を押し出す。両端を 2 回書いて打ち消す。
        for _ in range(2):
            for name, value in frames.items():
                setattr(scene, name, value)
        scene.frame_set(current)
