import * as THREE from 'three';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { DRACOLoader } from 'three/addons/loaders/DRACOLoader.js';
import { KTX2Loader } from 'three/addons/loaders/KTX2Loader.js';
import { MeshoptDecoder } from 'three/addons/libs/meshopt_decoder.module.js';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
import { SceneView } from './scene-view.js';

const $ = id => document.getElementById(id);

const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true });
renderer.toneMapping = THREE.NeutralToneMapping;
document.body.prepend(renderer.domElement);

const scene = new THREE.Scene();
scene.environment = new THREE.PMREMGenerator(renderer).fromScene(new RoomEnvironment(), 0.04).texture;
scene.environmentIntensity = 0.55;
const sun = new THREE.DirectionalLight(0xffffff, 1.2);
sun.position.set(-2, 4, 3);
scene.add(sun);

const camera = new THREE.PerspectiveCamera(40, 1, 0.01, 1000);
const view = new SceneView(camera, renderer.domElement);

const loader = new GLTFLoader()
  .setDRACOLoader(new DRACOLoader())
  .setKTX2Loader(new KTX2Loader().setTranscoderPath('three/addons/libs/basis/').detectSupport(renderer))
  .setMeshoptDecoder(MeshoptDecoder);

const timer = new THREE.Timer();
const bounds = new THREE.Sphere();
const THUMB_W = 224, THUMB_H = 168;
const THUMB_MAX_BYTES = 200 * 1024 * 1024; // これより大きいファイルは一覧に名前だけ出す
const THUMB_CACHE_LIMIT = 3000;
const thumbCamera = new THREE.PerspectiveCamera(40, THUMB_W / THUMB_H);
const files = [];           // { id, name, path, size, key, button, visible, done, changed }。id は「フォルダ番号/そこからの相対パス」
const waiting = new Set();  // 一覧で見えていて、サムネイルがまだ無い項目
let listed, pendingStep = 0, current = '', shown = '', loading = null, thumbLoading = null;
let model, grid, mixer, clips = [], clipIndex = 0, playing = false, wireframe = false, showGrid = true, dirty = true;

function showMessage(text, canOpen = false) {
  $('message').hidden = !text;
  $('text').textContent = text;
  $('open').hidden = !canOpen;
}

const FRONT = new THREE.Vector3(0.55, 0.4, 1).normalize(); // 開いた時にモデルを見る方向

function fitDistance(cam, sphere) {
  const halfV = THREE.MathUtils.degToRad(cam.fov / 2);
  const half = Math.min(halfV, Math.atan(Math.tan(halfV) * cam.aspect));
  return sphere.radius / Math.sin(half) * 1.05;
}

function setRange(cam, sphere) {
  cam.near = sphere.radius / 500;
  cam.far = sphere.radius * 200;
  cam.updateProjectionMatrix();
}

function measure(object, sphere) {
  object.updateMatrixWorld(true);
  const box = new THREE.Box3().setFromObject(object);
  if (box.isEmpty()) box.set(new THREE.Vector3(-.5, -.5, -.5), new THREE.Vector3(.5, .5, .5));
  box.getBoundingSphere(sphere);
  sphere.radius ||= 1;
  return box;
}

function dispose(object) {
  object.traverse(o => {
    o.geometry?.dispose();
    o.skeleton?.dispose();
    for (const m of [o.material ?? []].flat()) {
      for (const v of Object.values(m)) if (v?.isTexture) { v.dispose(); v.source.data?.close?.(); }
      m.dispose();
    }
  });
}

function fit() {
  view.focus(bounds.center, fitDistance(camera, bounds));
}

function setWireframe(on) {
  wireframe = on;
  model?.traverse(o => {
    if (o.isMesh) for (const m of [o.material].flat()) m.wireframe = on;
  });
  dirty = true;
}

function setPlaying(on) {
  playing = on;
  $('play').textContent = on ? '停止' : '再生';
}

function selectClip(index) {
  mixer.stopAllAction();
  clipIndex = index;
  mixer.clipAction(clips[index]).play();
  [...$('clips').children].forEach((b, i) => b.setAttribute('aria-pressed', i === index));
  setPlaying(true);
}

function describe(size) {
  const materials = new Set(), textures = new Set();
  let triangles = 0, vertices = 0;
  model.traverse(o => {
    if (!o.geometry) return;
    const { index, attributes } = o.geometry;
    const count = o.count ?? 1; // InstancedMesh の個数
    vertices += attributes.position.count * count;
    if (o.isMesh) triangles += (index ?? attributes.position).count / 3 * count;
    for (const m of [o.material].flat()) {
      materials.add(m);
      for (const v of Object.values(m)) if (v?.isTexture) textures.add(v.source);
    }
  });
  const n = v => Math.round(v).toLocaleString('ja-JP');
  const m = v => Number(v.toPrecision(3));
  $('info').textContent = [
    `三角形 ${n(triangles)}　頂点 ${n(vertices)}`,
    `マテリアル ${materials.size}　テクスチャ ${textures.size}　アニメ ${clips.length}`,
    `幅 ${m(size.x)} × 高さ ${m(size.y)} × 奥行 ${m(size.z)} m`,
  ].join('\n');
}

function clear() {
  if (!model) return;
  setPlaying(false);
  mixer.stopAllAction();
  scene.remove(model, grid);
  dispose(model);
  grid.dispose();
  model = grid = mixer = undefined;
  clips = [];
  $('info').textContent = '';
  $('anim').hidden = true;
  dirty = true;
}

// keep: 同じファイルの読み直し。視点とアニメの種類・位置・再生状態を引き継ぐ
function show(gltf, keep) {
  const last = keep && clips.length ? { index: clipIndex, name: clips[clipIndex].name, time: mixer.clipAction(clips[clipIndex]).time, playing } : null;
  clear();
  model = gltf.scene;
  clips = gltf.animations;
  scene.add(model);
  const box = measure(model, bounds);

  const step = 10 ** Math.floor(Math.log10(bounds.radius));
  const cells = 2 * Math.ceil(bounds.radius * 2 / step);
  grid = new THREE.GridHelper(cells * step, cells, 0x8a8d91, 0x5d6064);
  grid.position.set(bounds.center.x, box.min.y, bounds.center.z);
  grid.visible = showGrid;
  scene.add(grid);

  mixer = new THREE.AnimationMixer(model);
  $('anim').hidden = !clips.length;
  $('clips').replaceChildren(...clips.map((c, i) => {
    const button = document.createElement('button');
    button.textContent = button.title = c.name || `アニメ ${i + 1}`;
    button.onclick = () => { button.blur(); selectClip(i); };
    return button;
  }));
  setPlaying(false);
  if (clips.length) {
    const named = last ? clips.findIndex(c => c.name === last.name) : 0;
    selectClip(named >= 0 ? named : Math.min(last.index, clips.length - 1));
    if (last) {
      const clip = clips[clipIndex];
      mixer.clipAction(clip).time = Math.min(last.time, clip.duration);
      mixer.update(0);
      setPlaying(last.playing);
    }
  }

  setWireframe(wireframe);
  describe(box.getSize(new THREE.Vector3()));
  setRange(camera, bounds);
  view.scale = bounds.radius;
  if (!keep) {
    view.yaw = Math.atan2(FRONT.x, FRONT.z);
    view.pitch = -Math.asin(FRONT.y);
    fit();
  }
  dirty = true;
  showMessage('');
}

const nameOf = id => id.slice(id.lastIndexOf('/') + 1);

async function load(id, signal) {
  const folder = 'model/' + id.split('/').slice(0, -1).map(encodeURIComponent).join('/') + '/';
  const response = await fetch(folder + encodeURIComponent(nameOf(id)), { signal });
  if (!response.ok) throw new Error(response.status === 404 ? 'ファイルが見つからない' : 'ファイルを読み取れない');
  return loader.parseAsync(await response.arrayBuffer(), folder);
}

async function open(id, reload = false) {
  const keep = reload && !!model && shown === id;
  loading?.abort();
  thumbLoading?.abort();
  const job = loading = new AbortController();
  current = id;
  document.title = nameOf(id);
  history.replaceState(null, '', '?model=' + encodeURIComponent(id)); // F5 で今のモデルを開き直す
  if (!keep) { markCurrent(); showMessage('読み込み中'); }
  try {
    const gltf = await load(id, job.signal);
    if (job !== loading) return dispose(gltf.scene);
    show(gltf, keep);
    shown = id;
    const file = files.find(f => f.id === id);
    if (file) file.changed = false;
  } catch (e) {
    if (job !== loading) return;
    console.error(e);
    if (keep) { // 書き込みの途中なら、終わった時にまた読み直す
      showMessage('');
      toast('変更後のファイルを開けない。変更前を表示中');
    } else {
      clear();
      showMessage(`${nameOf(id)} を開けない。\n${e.message}`, true);
    }
  }
  loading = null;
  listed ??= requestAnimationFrame(() => setTimeout(() => listFiles().catch(console.error))); // 最初のモデルを画面に出してから
  makeThumbs();
}

function step(delta) {
  if (!files.length) { pendingStep += delta; return; } // 一覧が届いてから動く
  const i = files.findIndex(f => f.id === current);
  const next = i < 0 ? 0 : (((i + delta) % files.length) + files.length) % files.length;
  if (next !== i) open(files[next].id);
}

function markCurrent() {
  for (const f of files) {
    if (f.id === current) {
      f.button.setAttribute('aria-current', 'true');
      f.button.scrollIntoView({ block: 'nearest' });
    } else f.button.removeAttribute('aria-current');
  }
}

async function listFiles() {
  const reloaded = performance.getEntriesByType('navigation')[0].type === 'reload'; // F5 ではフォルダを探し直す
  files.push(...await (await fetch(reloaded ? 'files?rescan' : 'files')).json());
  const observer = new IntersectionObserver(entries => {
    for (const { target, isIntersecting } of entries) {
      target.file.visible = isIntersecting;
      if (isIntersecting && !target.file.done) waiting.add(target.file);
      else waiting.delete(target.file);
    }
    makeThumbs();
  }, { root: $('strip'), rootMargin: '200px 0px' });
  for (const file of files) {
    const button = file.button = document.createElement('button');
    const label = document.createElement('span');
    label.textContent = file.name;
    button.title = file.path;
    button.append(document.createElement('i'), label);
    button.file = file;
    button.onclick = () => { button.blur(); if (file.id !== current) open(file.id); };
    observer.observe(button);
  }
  $('strip').append(...files.map(f => f.button));
  if (!files.some(f => f.id !== current)) { document.body.classList.remove('strip'); resize(); }
  markCurrent();
  if (files.length && pendingStep) step(pendingStep);
}

// 本体のキャンバスの隅に描いて写し取り、同じ処理の中で本体を描き直すので画面には出ない
function snapshot(object) {
  const sphere = new THREE.Sphere();
  measure(object, sphere);
  thumbCamera.position.copy(FRONT).multiplyScalar(fitDistance(thumbCamera, sphere)).add(sphere.center);
  thumbCamera.lookAt(sphere.center);
  setRange(thumbCamera, sphere);
  const hidden = [model, grid].filter(o => o && o !== object && o.visible);
  for (const o of hidden) o.visible = false;
  if (object !== model) scene.add(object);
  const ratio = renderer.getPixelRatio(), canvas = renderer.domElement;
  const picture = new OffscreenCanvas(THUMB_W, THUMB_H);
  try {
    renderer.setViewport(0, 0, THUMB_W / ratio, THUMB_H / ratio);
    renderer.render(scene, thumbCamera);
    picture.getContext('2d').drawImage(canvas, 0, canvas.height - THUMB_H, THUMB_W, THUMB_H, 0, 0, THUMB_W, THUMB_H);
  } finally {
    if (object !== model) scene.remove(object);
    for (const o of hidden) o.visible = true;
    renderer.setViewport(0, 0, canvas.width / ratio, canvas.height / ratio);
    renderer.render(scene, camera);
  }
  return picture.convertToBlob({ type: 'image/webp', quality: 0.7 });
}

function setPicture(file, element) {
  const old = file.button.firstChild;
  if (old.src) URL.revokeObjectURL(old.src);
  old.replaceWith(element);
}

function setThumb(file, blob) {
  file.done = true;
  waiting.delete(file);
  const img = new Image();
  img.alt = '';
  img.src = URL.createObjectURL(blob);
  setPicture(file, img);
}

function skipThumb(file, reason) {
  file.done = true;
  waiting.delete(file);
  const note = document.createElement('i');
  note.textContent = reason;
  setPicture(file, note);
}

const thumbCache = caches.open('thumbs');
const thumbUrl = key => 'thumb/' + key;

async function saveThumb(file, picture) {
  const { key } = file;
  file.done = true;
  const blob = await picture;
  if (file.key !== key) return; // 作っている間にファイルが変わった
  setThumb(file, blob);
  const cache = await thumbCache;
  await cache.put(thumbUrl(key), new Response(blob));
  const keys = await cache.keys();
  for (const old of keys.slice(0, Math.max(0, keys.length - THUMB_CACHE_LIMIT))) await cache.delete(old);
}

// 上書き保存されたファイルの絵を、作り直す対象にする。新しい絵ができるまで今の絵を出しておく
async function markChanged() {
  if (!files.length) return;
  const latest = new Map((await (await fetch('files')).json()).map(f => [f.id, f]));
  const cache = await thumbCache;
  for (const file of files) {
    const now = latest.get(file.id);
    if (!now || now.key === file.key) continue;
    cache.delete(thumbUrl(file.key));
    Object.assign(file, { key: now.key, size: now.size, changed: true, done: false });
    if (file.visible) waiting.add(file);
  }
}
chrome.webview.addEventListener('message', async ({ data: ids }) => {
  await markChanged().catch(console.error);
  const hit = ids.some(id => id ? id.toLowerCase() === current.toLowerCase() : files.find(f => f.id === current)?.changed);
  if (current && hit) open(current, true);
  else makeThumbs();
});

// 本体の読み込みが終わってから、見えている項目だけを 1 個ずつ作る
async function makeThumbs() {
  if (thumbLoading || loading) return;
  const job = thumbLoading = new AbortController();
  while (waiting.size && !job.signal.aborted) {
    await new Promise(r => requestIdleCallback(r, { timeout: 500 }));
    const [file] = waiting;
    if (!file || job.signal.aborted) break;
    const { key } = file;
    try {
      const cached = await (await thumbCache).match(thumbUrl(key));
      const blob = await cached?.blob();
      if (file.key !== key) continue;
      if (blob) setThumb(file, blob);
      else if (file.id === current && model && !wireframe && !file.changed) await saveThumb(file, snapshot(model));
      else if (file.size > THUMB_MAX_BYTES) skipThumb(file, '大容量');
      else {
        const gltf = await load(file.id, job.signal);
        try {
          if (file.key === key && !file.done && !job.signal.aborted) await saveThumb(file, snapshot(gltf.scene));
        } finally {
          dispose(gltf.scene);
        }
      }
    } catch (e) {
      if (job.signal.aborted) break;
      if (file.key !== key) continue;
      console.warn(file.name, e);
      skipThumb(file, '開けない');
    }
  }
  thumbLoading = null;
  if (waiting.size) makeThumbs();
}

const SEARCHING = 'フォルダから GLB を探している';

// パスを知っているのはホスト側だけなので、ドロップしたファイルはホストに開かせる
const openFiles = files => files.length && chrome.webview.postMessageWithAdditionalObjects('open', [...files]);

// 一覧の幅は、列の数とサムネイルの大きさで決まる。計算は index.html の --strip と同じ
const STRIP_EDGE = 19, CELL_GAP = 4, VIEW_MIN_W = 400;
const settings = await fetch('settings').then(r => r.json()).catch(() => null) ?? {}; // local.settings が無いか壊れていれば既定値
let columns = Math.max(1, Math.round(settings.columns) || 1);
$('cell').value = settings.cell ?? 120;

const columnsIn = width => (width - STRIP_EDGE) / (Number($('cell').value) + CELL_GAP);

// ウィンドウが狭い間だけ列を減らし、選んだ列の数は覚えておく
function layoutStrip() {
  const fit = Math.max(1, Math.floor(columnsIn(innerWidth - VIEW_MIN_W)));
  const shown = Math.min(columns, fit);
  document.body.style.setProperty('--cols', shown);
  document.body.style.setProperty('--cell', $('cell').value + 'px');
  $('count').textContent = shown + ' 列';
  $('fewer').disabled = shown <= 1;
  $('more').disabled = shown >= fit;
  return shown;
}

function setColumns(count) {
  columns = Math.max(1, count);
  columns = layoutStrip(); // 入り切らない分は捨てる
  resize();
  markCurrent();
}

const saveSettings = () => chrome.webview.postMessage({ columns, cell: Number($('cell').value) });
$('fewer').onclick = $('more').onclick = e => {
  setColumns(layoutStrip() + (e.target.id === 'more' ? 1 : -1));
  saveSettings();
  e.target.blur();
};
$('cell').oninput = () => { resize(); markCurrent(); };
$('cell').onchange = () => { saveSettings(); $('cell').blur(); };

$('grip').onpointerdown = e => {
  if (e.button !== 0) return;
  e.preventDefault();
  $('grip').setPointerCapture(e.pointerId);
  $('grip').classList.add('drag');
};
$('grip').onpointermove = e => {
  if (!$('grip').hasPointerCapture(e.pointerId)) return;
  const wanted = Math.round(columnsIn(innerWidth - e.clientX));
  if (wanted !== columns) setColumns(wanted);
};
$('grip').onlostpointercapture = () => {
  $('grip').classList.remove('drag');
  saveSettings();
};

function resize() {
  layoutStrip();
  renderer.setPixelRatio(devicePixelRatio);
  const width = innerWidth - (document.body.classList.contains('strip') ? $('strip').offsetWidth : 0);
  renderer.setSize(width, innerHeight);
  camera.aspect = width / Math.max(innerHeight, 1);
  camera.updateProjectionMatrix();
  dirty = true;
}

const shortcuts = {
  ArrowLeft: () => step(-1),
  ArrowRight: () => step(1),
  KeyT: () => { if (files.length) { document.body.classList.toggle('strip'); resize(); } },
  KeyF: fit,
  KeyW: () => setWireframe(!wireframe),
  KeyG: () => { showGrid = !showGrid; if (grid) grid.visible = showGrid; dirty = true; },
  KeyB: () => document.body.classList.toggle('light'),
  KeyH: () => { $('info').hidden = $('keys').hidden = !$('keys').hidden; },
  Space: () => clips.length && setPlaying(!playing),
  Escape: () => window.close(),
};

// Blender のテンキー視点。glTF は +Z が正面なので、yaw 0 が前になる
const QUARTER = Math.PI / 2, STEP = Math.PI / 12;
const viewKeys = {
  Numpad1: ctrl => view.look(ctrl ? Math.PI : 0, 0),
  Numpad3: ctrl => view.look(ctrl ? -QUARTER : QUARTER, 0),
  Numpad7: ctrl => view.look(0, ctrl ? QUARTER : -QUARTER),
  Numpad9: () => view.look(view.yaw + Math.PI, view.pitch),
  Numpad4: () => view.look(view.yaw - STEP, view.pitch),
  Numpad6: () => view.look(view.yaw + STEP, view.pitch),
  Numpad8: () => view.look(view.yaw, view.pitch - STEP),
  Numpad2: () => view.look(view.yaw, view.pitch + STEP),
  NumpadAdd: () => view.zoomStep(1),
  NumpadSubtract: () => view.zoomStep(-1),
  NumpadDecimal: fit,
  Home: fit,
};

addEventListener('keydown', e => {
  const move = viewKeys[e.code];
  if (move && !e.altKey && !e.metaKey) {
    e.preventDefault();
    if (model && !view.flying) move(e.ctrlKey);
    return;
  }
  if (e.ctrlKey || e.altKey || e.metaKey || e.repeat || view.flying) return;
  const run = shortcuts[e.code];
  if (!run || (e.code === 'Space' && e.target.closest?.('button'))) return;
  if (!model && e.code === 'KeyF') return;
  e.preventDefault();
  run();
});
addEventListener('resize', resize);
addEventListener('dragover', e => e.preventDefault());
addEventListener('drop', e => {
  e.preventDefault();
  if ([...e.dataTransfer.items].some(i => i.webkitGetAsEntry()?.isDirectory)) toast(SEARCHING, 600000); // 見つかると画面が切り替わる
  openFiles(e.dataTransfer.files);
});
view.onChange = () => { dirty = true; };
let toastTimer;
function toast(text, ms = 4000) {
  $('toast').textContent = text;
  $('toast').hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { $('toast').hidden = true; }, ms);
}
view.onSpeed = speed => toast(`移動の速さ ${speed.toFixed(2)}`, 1200);
$('open').onclick = () => $('file').click();
$('file').onchange = e => { openFiles(e.target.files); e.target.value = ''; };
$('play').onclick = e => { setPlaying(!playing); e.target.blur(); };

resize();
renderer.setAnimationLoop(time => {
  timer.update(time);
  view.update(Math.min(timer.getDelta(), 0.1));
  if (playing) { mixer.update(timer.getDelta()); dirty = true; }
  if (dirty) { renderer.render(scene, camera); dirty = false; }
});

const query = new URLSearchParams(location.search), id = query.get('model');
if (id) {
  document.body.classList.add('strip'); // 後から一覧が出ても表示がずれないよう場所を取っておく
  resize();
  open(id);
}
else if (query.has('searching')) showMessage(SEARCHING);
else showMessage(query.has('empty') ? `GLB が見つからない。\n${query.get('empty')}` : 'GLB かフォルダをここにドロップ', true);
