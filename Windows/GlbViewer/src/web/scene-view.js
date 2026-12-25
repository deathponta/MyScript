import { Euler, MathUtils, Vector3 } from 'three';

const TURN = 0.003;          // 1px あたりの回転(rad)
const WHEEL_PAN = 40;        // Shift / Ctrl + ホイール 1目盛りの移動(px)
const PITCH_LIMIT = Math.PI / 2 - 0.001;
const FLY_KEYS = { KeyW: [0, 0, -1], KeyS: [0, 0, 1], KeyA: [-1, 0, 0], KeyD: [1, 0, 0], KeyQ: [0, -1, 0], KeyE: [0, 1, 0] };
const FLY_START = ['KeyW', 'KeyA', 'KeyS', 'KeyD'];

// マウスで視点を動かす。右ボタン + WASD は Unity のウォークスルー、それ以外は Blender の 3D ビューポートに合わせる
export class SceneView {
  pivot = new Vector3();
  distance = 1;
  yaw = 0;
  pitch = 0;
  scale = 1;                 // モデルの半径。移動の速さと拡大の限界に使う
  speed = 1;
  onChange = () => {};
  onSpeed = () => {};
  #camera;
  #element;
  #drag = null;              // { mode, button, x, y }
  #held = new Set();
  #velocity = new Vector3();

  constructor(camera, element) {
    this.#camera = camera;
    this.#element = element;
    element.addEventListener('pointerdown', e => {
      if (this.#drag) return;
      // Alt + 左は、Blender の「3ボタンマウスを再現」と同じく中ボタンの代わり
      const middle = e.button === 1 || (e.button === 0 && e.altKey);
      const mode = middle ? (e.shiftKey ? 'pan' : e.ctrlKey ? 'zoom' : 'orbit') : e.button === 2 ? 'ready' : null;
      if (!mode) return;
      this.#drag = { mode, button: [1, 4, 2][e.button], x: e.clientX, y: e.clientY };
      element.setPointerCapture(e.pointerId);
      element.style.cursor = { orbit: 'move', pan: 'grabbing', zoom: 'ns-resize', ready: '' }[mode];
      startFlying();
    });
    // 右ボタンだけでは動かさない。WASD のどれかが加わった時に歩き始め、右ボタンを離すまで続く
    const startFlying = () => {
      if (this.#drag?.mode !== 'ready' || !FLY_START.some(code => this.#held.has(code))) return;
      this.#drag.mode = 'fly';
      element.style.cursor = 'none';
      lock();
    };
    // 歩いている間はカーソルを押した位置に留める。画面の端で視点が止まることも無くなる
    const locked = () => document.pointerLockElement === element;
    const lock = async () => {
      try { await element.requestPointerLock(); } catch { return; } // 固定できない時は普通のドラッグとして続ける
      if (!this.flying) document.exitPointerLock(); // 固定が済む前にボタンを離した
    };
    const end = () => {
      if (locked()) document.exitPointerLock();
      this.#drag = null;
      this.#velocity.set(0, 0, 0);
      element.style.cursor = '';
    };
    element.addEventListener('pointermove', e => {
      if (!this.#drag) return;
      if (!(e.buttons & this.#drag.button)) return end(); // 別のボタンを押したまま、始めたボタンだけ離した
      const dx = locked() ? e.movementX : e.clientX - this.#drag.x;
      const dy = locked() ? e.movementY : e.clientY - this.#drag.y;
      this.#drag.x = e.clientX;
      this.#drag.y = e.clientY;
      this.#move(dx, dy);
    });
    element.addEventListener('pointerup', end);
    element.addEventListener('lostpointercapture', () => { if (!locked()) end(); }); // 固定するとキャプチャは外れる
    document.addEventListener('pointerlockchange', () => { if (!locked() && this.flying) end(); });
    element.addEventListener('mousedown', e => { if (e.button === 1) e.preventDefault(); }); // 自動スクロールを止める
    element.addEventListener('wheel', e => {
      e.preventDefault();
      const delta = e.deltaY || e.deltaX; // Shift を押すと横スクロールとして届く
      if (this.flying) {
        this.speed = MathUtils.clamp(this.speed * (delta < 0 ? 1.25 : 0.8), 0.05, 20);
        this.onSpeed(this.speed);
      } else if (e.shiftKey) this.#pan(0, -Math.sign(delta) * WHEEL_PAN);
      else if (e.ctrlKey) this.#pan(Math.sign(delta) * WHEEL_PAN, 0);
      else this.#zoom(delta * 0.0012);
    }, { passive: false });

    addEventListener('keydown', e => {
      if (e.key === 'Alt') e.preventDefault(); // Alt を離した時にウィンドウメニューへ移らせない
      this.#held.add(e.code);
      startFlying();
    });
    addEventListener('keyup', e => {
      if (e.key === 'Alt') e.preventDefault();
      this.#held.delete(e.code);
    });
    addEventListener('blur', () => { this.#held.clear(); end(); });
  }

  get flying() { return this.#drag?.mode === 'fly'; }

  // 向きは変えずに、球の全体が入る位置へ動く
  focus(center, distance) {
    this.pivot.copy(center);
    this.distance = distance;
    this.#place();
  }

  look(yaw, pitch) {
    this.yaw = yaw;
    this.pitch = MathUtils.clamp(pitch, -PITCH_LIMIT, PITCH_LIMIT);
    this.#place();
  }

  zoomStep(direction) { this.#zoom(-direction * 0.18); }

  update(seconds) {
    if (!this.flying) return;
    const target = new Vector3();
    for (const [code, axis] of Object.entries(FLY_KEYS)) if (this.#held.has(code)) target.add(new Vector3(...axis));
    const boost = this.#held.has('ShiftLeft') || this.#held.has('ShiftRight') ? 4 : 1;
    target.normalize().applyQuaternion(this.#camera.quaternion).multiplyScalar(this.scale * 1.5 * this.speed * boost);
    this.#velocity.lerp(target, 1 - Math.exp(-12 * seconds));
    if (this.#velocity.length() < this.scale * 1e-4) return;
    this.pivot.addScaledVector(this.#velocity, seconds);
    this.#place();
  }

  #move(dx, dy) {
    const { mode } = this.#drag;
    if (mode === 'ready') return;
    if (mode === 'pan') return this.#pan(-dx, dy);
    if (mode === 'zoom') return this.#zoom(dy * 0.005); // 上へ動かすと近づく
    this.yaw -= dx * TURN;
    this.pitch = MathUtils.clamp(this.pitch - dy * TURN, -PITCH_LIMIT, PITCH_LIMIT);
    if (mode === 'fly') this.pivot.copy(this.#camera.position).sub(this.#back()); // カメラの位置を保ち、注視点のほうを動かす
    this.#place();
  }

  // 視点を画面の右・上へ、px 単位で動かす
  #pan(right, up) {
    const perPixel = 2 * this.distance * Math.tan(MathUtils.degToRad(this.#camera.fov / 2)) / this.#element.clientHeight;
    this.pivot.add(new Vector3(right, up, 0).multiplyScalar(perPixel).applyQuaternion(this.#camera.quaternion));
    this.#place();
  }

  #zoom(amount) {
    this.distance = MathUtils.clamp(this.distance * Math.exp(amount), this.scale / 100, this.scale * 50);
    this.#place();
  }

  #back() {
    return new Vector3(0, 0, this.distance).applyEuler(new Euler(this.pitch, this.yaw, 0, 'YXZ'));
  }

  #place() {
    this.#camera.rotation.set(this.pitch, this.yaw, 0, 'YXZ');
    this.#camera.position.copy(this.pivot).add(this.#back());
    this.onChange();
  }
}
