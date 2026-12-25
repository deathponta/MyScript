import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { DRACOLoader } from 'three/addons/loaders/DRACOLoader.js';
import { KTX2Loader } from 'three/addons/loaders/KTX2Loader.js';
import { MeshoptDecoder } from 'three/addons/libs/meshopt_decoder.module.js';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';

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
const controls = new OrbitControls(camera, renderer.domElement);
controls.enableDamping = true;
controls.dampingFactor = 0.15;

const loader = new GLTFLoader()
  .setDRACOLoader(new DRACOLoader())
  .setKTX2Loader(new KTX2Loader().setTranscoderPath('three/addons/libs/basis/').detectSupport(renderer))
  .setMeshoptDecoder(MeshoptDecoder);

const timer = new THREE.Timer();
const bounds = new THREE.Sphere();
let model, grid, mixer, clips = [], playing = false, wireframe = false, showGrid = true, dirty = true;

function showMessage(text, canOpen = false) {
  $('message').hidden = !text;
  $('text').textContent = text;
  $('open').hidden = !canOpen;
}

function fit() {
  const halfV = THREE.MathUtils.degToRad(camera.fov / 2);
  const half = Math.min(halfV, Math.atan(Math.tan(halfV) * camera.aspect));
  const distance = bounds.radius / Math.sin(half) * 1.05;
  camera.position.set(0.55, 0.4, 1).setLength(distance).add(bounds.center);
  camera.near = bounds.radius / 500;
  camera.far = bounds.radius * 200;
  camera.updateProjectionMatrix();
  controls.minDistance = bounds.radius / 100;
  controls.maxDistance = bounds.radius * 50;
  controls.target.copy(bounds.center);
  controls.update();
  dirty = true;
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
  mixer.clipAction(clips[index]).play();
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

function show(gltf, name) {
  if (model) scene.remove(model);
  if (grid) scene.remove(grid);
  model = gltf.scene;
  clips = gltf.animations;
  scene.add(model);
  model.updateMatrixWorld(true);

  const box = new THREE.Box3().setFromObject(model);
  if (box.isEmpty()) box.set(new THREE.Vector3(-.5, -.5, -.5), new THREE.Vector3(.5, .5, .5));
  box.getBoundingSphere(bounds);
  bounds.radius ||= 1;

  const step = 10 ** Math.floor(Math.log10(bounds.radius));
  const cells = 2 * Math.ceil(bounds.radius * 2 / step);
  grid = new THREE.GridHelper(cells * step, cells, 0x8a8d91, 0x5d6064);
  grid.position.set(bounds.center.x, box.min.y, bounds.center.z);
  grid.visible = showGrid;
  scene.add(grid);

  mixer = new THREE.AnimationMixer(model);
  $('anim').hidden = !clips.length;
  $('clip').replaceChildren(...clips.map((c, i) => new Option(c.name || `アニメ ${i + 1}`, i)));
  setPlaying(false);
  if (clips.length) selectClip(0);

  setWireframe(wireframe);
  describe(box.getSize(new THREE.Vector3()));
  fit();
  document.title = name;
  showMessage('');
}

async function open(name, load) {
  showMessage('読み込み中');
  try {
    show(await load(), name);
  } catch (e) {
    console.error(e);
    showMessage(`${name} を開けない。\n${e.message}`, true);
  }
}

const openFile = file => file && open(file.name, async () => loader.parseAsync(await file.arrayBuffer(), ''));

function resize() {
  renderer.setPixelRatio(devicePixelRatio);
  renderer.setSize(innerWidth, innerHeight);
  camera.aspect = innerWidth / Math.max(innerHeight, 1);
  camera.updateProjectionMatrix();
  dirty = true;
}

const shortcuts = {
  KeyF: fit,
  KeyW: () => setWireframe(!wireframe),
  KeyG: () => { showGrid = !showGrid; if (grid) grid.visible = showGrid; dirty = true; },
  KeyB: () => document.body.classList.toggle('light'),
  KeyH: () => { $('info').hidden = $('keys').hidden = !$('keys').hidden; },
  Space: () => clips.length && setPlaying(!playing),
  Escape: () => window.close(),
};

addEventListener('keydown', e => {
  if (e.ctrlKey || e.altKey || e.metaKey || e.repeat) return;
  const run = shortcuts[e.code];
  if (!run || (e.code === 'Space' && e.target.closest?.('button, select'))) return;
  if (e.target.matches?.('select') && e.code !== 'Escape') return;
  if (!model && e.code === 'KeyF') return;
  e.preventDefault();
  run();
});
addEventListener('resize', resize);
addEventListener('dragover', e => e.preventDefault());
addEventListener('drop', e => { e.preventDefault(); openFile(e.dataTransfer.files[0]); });
controls.addEventListener('change', () => { dirty = true; });
$('open').onclick = () => $('file').click();
$('file').onchange = e => { openFile(e.target.files[0]); e.target.value = ''; };
$('play').onclick = e => { setPlaying(!playing); e.target.blur(); };
$('clip').onchange = e => { selectClip(e.target.value); e.target.blur(); };

resize();
renderer.setAnimationLoop(time => {
  timer.update(time);
  controls.update();
  if (playing) { mixer.update(timer.getDelta()); dirty = true; }
  if (dirty) { renderer.render(scene, camera); dirty = false; }
});

const name = new URLSearchParams(location.search).get('model');
if (name) open(name, () => loader.loadAsync('model/' + encodeURIComponent(name)));
else showMessage('GLB をここにドロップ', true);
