<template>
  <div class="page seedmap">
    <div class="head">
      <div>
        <div class="page-title">种子地图</div>
        <div class="page-sub">按游戏真实算法（cubiomes）生成群系与结构位置；2D 俯视 / 3D 漫游可切换</div>
      </div>
      <button class="btn" :disabled="!ready" @click="render"><Icon name="refresh" :size="14" :class="{ spin: rendering }" /> 重新生成</button>
    </div>

    <div class="card controls">
      <div class="ctrl-row">
        <label class="ctrl">
          <span class="tiny muted">游戏版本</span>
          <select v-model.number="mc" class="select" @change="onVersionChange">
            <option v-for="v in meta?.versions || []" :key="v.mc" :value="v.mc">{{ v.name }}</option>
          </select>
        </label>
        <label class="ctrl grow" style="max-width: 220px">
          <span class="tiny muted">种子</span>
          <input v-model="seed" class="input num" placeholder="世界种子" @keyup.enter="render" />
        </label>
        <label class="ctrl">
          <span class="tiny muted">缩放</span>
          <select v-model.number="scale" class="select" @change="render">
            <option v-for="s in meta?.scales || []" :key="s" :value="s">1:{{ s }}</option>
          </select>
        </label>
        <label class="ctrl">
          <span class="tiny muted">中心 X</span>
          <input v-model.number="centerX" class="input num" style="width: 96px" @keyup.enter="render" />
        </label>
        <label class="ctrl">
          <span class="tiny muted">中心 Z</span>
          <input v-model.number="centerZ" class="input num" style="width: 96px" @keyup.enter="render" />
        </label>
        <button class="btn sm" @click="centerAtSpawn" title="把视图移到世界出生点">出生点</button>
        <label class="check">
          <input type="checkbox" v-model="largeBiomes" @change="render" /> 巨型群系
        </label>
      </div>

      <div class="ctrl-row dim-row">
        <div class="dim-tabs">
          <button v-for="d in meta?.dims || []" :key="d.id" class="dim-tab" :class="{ on: dim === d.id }" @click="setDim(d.id)">
            <Icon :name="d.id === 0 ? 'globe' : d.id === -1 ? 'wind' : 'moon'" :size="15" /> {{ d.name }}
          </button>
        </div>
        <div class="grow"></div>
        <label class="check">
          <input type="checkbox" v-model="showStructures" @change="render" /> 显示结构
        </label>
        <span class="tiny muted" :title="versionNote">{{ statusText }}</span>
      </div>
    </div>

    <div class="map-wrap">
      <div class="card map-card">
        <!-- 2D / 3D 视图切换 -->
        <div class="view-bar">
          <div class="view-tabs">
            <button class="view-tab" :class="{ on: view === '2d' }" @click="setView('2d')">
              <Icon name="map" :size="14" /> 2D 俯视
            </button>
            <button class="view-tab" :class="{ on: view === '3d' }" @click="setView('3d')">
              <Icon name="cube" :size="14" /> 3D 漫游
            </button>
          </div>
          <span v-if="view === '2d'" class="tiny muted">滚轮缩放（以鼠标位置为中心）· 点击地图把该处移到中心</span>
          <span v-else class="tiny muted">WASD 移动 · 空格上升 · Shift 下降 · 点击画面后移动鼠标转视角 · Esc 释放鼠标 · 滚轮调速</span>
          <div class="grow"></div>
          <span v-if="view === '3d'" class="tiny muted num">速度 ×{{ speedMul.toFixed(1) }} · 高度 {{ camHeight }}</span>
        </div>

        <!-- 2D 俯视 -->
        <div class="map-stage" ref="stage" v-show="view === '2d'" @click="onMapClick" @wheel.prevent="onWheel2d">
          <img v-if="img" :src="img" class="map-img" alt="群系地图" draggable="false" />
          <div v-else class="map-placeholder">
            <div v-if="rendering" class="row"><Icon name="refresh" :size="16" class="spin" /> 正在计算群系…</div>
            <div v-else>{{ renderError || '调整参数后点「重新生成」' }}</div>
          </div>

          <!-- 结构图标层 -->
          <template v-if="img && showStructures">
            <div v-for="(s, i) in shownHits" :key="i" class="struct-pin"
                 :style="{ left: pctX(s.x) + '%', top: pctZ(s.z) + '%' }"
                 :title="nameOf(s.type) + '  X ' + s.x + '  Z ' + s.z">
              <StructureIcon :type="s.type" :size="pinSize" :label="nameOf(s.type)" />
            </div>
            <div v-if="result?.spawn" class="spawn-pin" :style="{ left: pctX(result.spawn.x) + '%', top: pctZ(result.spawn.z) + '%' }" title="世界出生点">
              <span class="spawn-dot"></span><span class="spawn-label">出生点</span>
            </div>
          </template>

          <div v-if="rendering && img" class="map-busy"><Icon name="refresh" :size="14" class="spin" /> 正在计算…</div>
        </div>

        <!-- 3D 漫游 -->
        <div class="map-stage gl-wrap" v-show="view === '3d'" @wheel.prevent="onWheel3d">
          <canvas ref="glcanvas" class="gl-canvas" @mousedown="onGlDown"></canvas>
          <div v-if="!glReady" class="map-placeholder">
            <div v-if="!result">先生成一张地图，再切到 3D</div>
            <div v-else-if="rendering">正在计算群系…</div>
            <div v-else>{{ glError || '当前环境不支持 WebGL2' }}</div>
          </div>
          <div v-if="glReady && !pointerLocked" class="gl-hint"><Icon name="mouse-pointer" :size="13" /> 点击画面开始用 WASD 漫游 · 拖动鼠标也可转视角</div>
          <div v-if="pointerLocked" class="gl-hint locked"><Icon name="check" :size="13" /> 鼠标已锁定 · Esc 释放 · 空格上升 / Shift 下降</div>
        </div>

        <div v-if="versionNote" class="tiny muted" style="padding: 6px 4px 0; color: var(--warn)">{{ versionNote }}</div>
        <div class="map-foot tiny muted">
          <span>范围 {{ result?.span || '—' }} × {{ result?.span || '—' }} 方块 · 左上角 ({{ result?.left ?? '—' }}, {{ result?.top ?? '—' }})</span>
          <span class="grow"></span>
          <span v-if="view === '2d'">点击地图可把该处设为视图中心</span>
          <span v-else>3D 高度是按群系估算的示意地形（非真实高度图）</span>
        </div>
      </div>

      <aside class="side">
        <div class="card side-card">
          <div class="section-title"><Icon name="flag" :size="15" /> 结构筛选 · {{ dimName }}</div>
          <div class="row" style="gap: 6px; margin: 8px 0">
            <button class="btn sm ghost" @click="selectAll">全选</button>
            <button class="btn sm ghost" @click="selectDefault">默认</button>
            <button class="btn sm ghost" @click="selectNone">清空</button>
          </div>
          <div class="struct-list">
            <label v-for="st in dimStructures" :key="st.type" class="struct-row">
              <input type="checkbox" :checked="visibleTypes.includes(st.type)" @change="toggleType(st.type)" />
              <StructureIcon :type="st.type" :size="24" />
              <span class="grow ellipsis">{{ st.name }}</span>
              <span class="tiny muted num">{{ countOf(st.type) || '' }}</span>
            </label>
            <div v-if="!dimStructures.length" class="tiny muted">这个维度没有可筛选的结构。</div>
          </div>
        </div>

        <div class="card side-card" v-if="shownHits.length">
          <div class="section-title"><Icon name="map" :size="15" /> 当前视图（{{ shownHits.length }} 个结构）</div>
          <div class="hit-list">
            <div v-for="(h, i) in topHits" :key="i" class="hit-row">
              <StructureIcon :type="h.type" :size="20" />
              <span class="grow ellipsis">{{ nameOf(h.type) }}</span>
              <span class="tiny muted num">{{ h.x }}, {{ h.z }}</span>
            </div>
            <div v-if="shownHits.length > topHits.length" class="tiny muted" style="margin-top: 4px">…还有 {{ shownHits.length - topHits.length }} 个（放大地图或筛选后查看）</div>
          </div>
        </div>
      </aside>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import StructureIcon from '../components/StructureIcon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const meta = ref<any>(null);
const ready = computed(() => !!meta.value && meta.value.available);
const mc = ref(0);
const seed = ref('12345');
const dim = ref(0);
const scale = ref(16);
const centerX = ref(0);
const centerZ = ref(0);
const largeBiomes = ref(false);
const showStructures = ref(true);
const visibleTypes = ref<number[]>([]);
const result = ref<any>(null);
const img = ref('');
const rendering = ref(false);
const renderError = ref('');
const stage = ref<HTMLElement | null>(null);
const pinSize = ref(22);
const versionNote = ref('');

const dimName = computed(() => (meta.value?.dims || []).find((d: any) => d.id === dim.value)?.name || '');
const dimStructures = computed(() => (meta.value?.structures || []).filter((s: any) => s.dim === dim.value));
const statusText = computed(() => result.value ? `${result.value.cells}×${result.value.cells} 格 · 1:${result.value.scale}` : '');

const shownHits = computed(() => {
  const r = result.value;
  if (!r || !showStructures.value) return [];
  return (r.structures || []).filter((s: any) => visibleTypes.value.includes(s.type));
});
const topHits = computed(() => shownHits.value.slice(0, 12));

function nameOf(type: number) { return (meta.value?.structures || []).find((s: any) => s.type === type)?.name || ('#' + type); }
function countOf(type: number) { return shownHits.value.filter((s: any) => s.type === type).length; }
function pctX(x: number) { const r = result.value; return r ? ((x - r.left) / r.span) * 100 : 0; }
function pctZ(z: number) { const r = result.value; return r ? ((z - r.top) / r.span) * 100 : 0; }

// 版本匹配：优先精确相等；否则取「不高于实例版本」里最新的一个；测试版(b1.7 等)不参与近似
function vt(s: string): number[] {
  return s.replace(/^b1\./i, '').split(/[.\-+ ]/).map((x) => parseInt(x) || 0);
}
function vle(a: number[], b: number[]): boolean {
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const x = a[i] || 0, y = b[i] || 0;
    if (x !== y) return x < y;
  }
  return true;
}
function pickVersion(vs: any[], inst: string): any {
  if (!inst) return null;
  const exact = vs.find((v: any) => v.name === inst);
  if (exact) return exact;
  if (/^b1\./i.test(inst)) return null;
  const target = vt(inst);
  const rel = vs.filter((v: any) => !/^b1\./i.test(v.name) && vle(vt(v.name), target));
  return rel.length ? rel[rel.length - 1] : null;
}

function selectDefault() {
  const defs = meta.value?.defaultShown || [];
  visibleTypes.value = dimStructures.value.filter((s: any) => defs.includes(s.type)).map((s: any) => s.type);
  if (!visibleTypes.value.length) visibleTypes.value = dimStructures.value.map((s: any) => s.type);
  render();
}
function selectAll() { visibleTypes.value = dimStructures.value.map((s: any) => s.type); render(); }
function selectNone() { visibleTypes.value = []; render(); }
function toggleType(t: number) {
  const i = visibleTypes.value.indexOf(t);
  if (i >= 0) visibleTypes.value.splice(i, 1); else visibleTypes.value.push(t);
  render();
}

function setDim(d: number) {
  dim.value = d;
  centerX.value = 0; centerZ.value = 0;
  selectDefault();
}

async function render() {
  if (rendering.value) { pendingRender = true; return; }
  rendering.value = true; renderError.value = '';
  const seq = ++renderSeq;
  try {
    const res = await invoke<any>('seedmap.render', {
      mc: mc.value, seed: String(seed.value || '0'), dim: dim.value, scale: scale.value,
      cells: 256, centerX: Number(centerX.value) || 0, centerZ: Number(centerZ.value) || 0,
      largeBiomes: largeBiomes.value, showStructures: showStructures.value,
      types: visibleTypes.value,
    });
    if (seq !== renderSeq) return;
    if (!res.ok) { renderError.value = res.error || '生成失败'; img.value = ''; result.value = null; }
    else {
      result.value = res;
      img.value = res.dataUrl;
      // 颜色网格来自 PNG（按群系着色）；3D 顶点的颜色与 2D 完全一致
      const im = new Image();
      im.onload = () => {
        try {
          const cv = document.createElement('canvas'); cv.width = res.cells; cv.height = res.cells;
          const c2 = cv.getContext('2d')!; c2.drawImage(im, 0, 0);
          colorsRGBA = c2.getImageData(0, 0, res.cells, res.cells).data;
        } catch { colorsRGBA = null; }
        if (view.value === '3d') { nextTick(() => { ensureGl(); buildMesh(); resetCamera(); }); }
      };
      im.src = res.dataUrl;
      centerX.value = res.left + Math.floor(res.span / 2); centerZ.value = res.top + Math.floor(res.span / 2);
      if (view.value === '3d') nextTick(() => { ensureGl(); buildMesh(); resetCamera(); });
    }
  } catch (e: any) { renderError.value = e.message; }
  finally { rendering.value = false; if (pendingRender) { pendingRender = false; render(); } }
}

let pendingRender = false;
let renderSeq = 0;

async function centerAtSpawn() {
  const sp = result.value?.spawn;
  if (sp) { centerX.value = sp.x; centerZ.value = sp.z; render(); }
  else toast('当前维度没有出生点（只有主世界有）', 'info');
}

// ---------------- 2D：点击居中 + 滚轮缩放 ----------------

function onMapClick(ev: MouseEvent) {
  const r = result.value;
  if (!r || rendering.value || !stage.value) return;
  const rect = stage.value.getBoundingClientRect();
  const fx = (ev.clientX - rect.left) / rect.width;
  const fz = (ev.clientY - rect.top) / rect.height;
  if (fx < 0 || fx > 1 || fz < 0 || fz > 1) return;
  centerX.value = Math.round(r.left + fx * r.span);
  centerZ.value = Math.round(r.top + fz * r.span);
  render();
}

let wheelTimer = 0;
function onWheel2d(ev: WheelEvent) {
  const r = result.value;
  const scales: number[] = meta.value?.scales || [1, 4, 16, 64, 256];
  if (!r || !stage.value) return;
  const idx = scales.indexOf(r.scale);
  if (idx < 0) return;
  const nextIdx = Math.min(scales.length - 1, Math.max(0, idx + (ev.deltaY > 0 ? 1 : -1)));
  if (nextIdx === idx) return;
  const next = scales[nextIdx];
  const rect = stage.value.getBoundingClientRect();
  const fx = Math.min(1, Math.max(0, (ev.clientX - rect.left) / rect.width));
  const fz = Math.min(1, Math.max(0, (ev.clientY - rect.top) / rect.height));
  const wx = r.left + fx * r.span, wz = r.top + fz * r.span;   // 鼠标下的方块坐标保持不动
  const nextSpan = r.cells * next;
  const nextLeft = Math.floor((wx - fx * nextSpan) / next) * next;
  const nextTop = Math.floor((wz - fz * nextSpan) / next) * next;
  centerX.value = nextLeft + nextSpan / 2; centerZ.value = nextTop + nextSpan / 2;
  scale.value = next;
  window.clearTimeout(wheelTimer);
  wheelTimer = window.setTimeout(() => { render(); }, 260);
}

watch(scale, () => { /* select @change 已经触发 render，这里不用重复 */ });

// ---------------- 3D：WebGL2 高度场 + WASD 漫游 ----------------

const view = ref<'2d' | '3d'>('2d');
const glcanvas = ref<HTMLCanvasElement | null>(null);
const glReady = ref(false);
const glError = ref('');
const pointerLocked = ref(false);
const speedMul = ref(1);
const camHeight = ref('—');

let gl: WebGL2RenderingContext | null = null;
let prog: WebGLProgram | null = null;
let vao: WebGLVertexArrayObject | null = null;
let posBuf: WebGLBuffer | null = null;
let colBuf: WebGLBuffer | null = null;
let nrmBuf: WebGLBuffer | null = null;
let idxBuf: WebGLBuffer | null = null;
let meshIndexCount = 0;
let meshN = 0;
let colorsRGBA: Uint8ClampedArray | null = null;
let raf = 0;
let lastT = 0;

let camX = 0, camY = 300, camZ = 800;
let yaw = 0, pitch = -0.45;
const keys = new Set<string>();
let dragging = false;
let lastMouse = { x: 0, y: 0 };
let attatched = false;

const FLOAT_BYTES = 4;
const STRIDE = 3 * FLOAT_BYTES;

function setView(v: '2d' | '3d') {
  view.value = v;
  if (v === '3d') {
    nextTick(async () => {
      await loadSeedTextures();
      ensureGl();
      if (gl) uploadSeedTexture();
      if (result.value) { buildMesh(); resetCamera(); }
      startLoop();
    });
  } else {
    stopLoop();
    if (document.pointerLockElement === glcanvas.value) document.exitPointerLock();
  }
}

// ---- 官方方块贴图图集：每种地形方块 2 个 tile（顶面 / 侧面）----
const SM_COLS = 8, SM_TILE = 32;
let smAtlas: HTMLCanvasElement | null = null, smGlTex: WebGLTexture | null = null, smRows = 1, smUV: WebGLBuffer | null = null;
let smLoading: Promise<void> | null = null;
function loadSeedTextures(): Promise<void> {
  if (smAtlas || smLoading) return smLoading || Promise.resolve();
  smLoading = (async () => {
    try {
      const res = await invoke<any>('seedmap.textures', { instance: state.info?.selectedInstance || '' });
      if (!res?.ok || !res.textures?.length) return;
      const n = res.textures.length;
      const rows = Math.max(1, Math.ceil((n * 2) / SM_COLS));
      const cv = document.createElement('canvas'); cv.width = SM_COLS * SM_TILE; cv.height = rows * SM_TILE;
      const c2 = cv.getContext('2d')!; c2.imageSmoothingEnabled = false;
      const jobs: Promise<void>[] = [];
      for (let i = 0; i < n; i++) {
        const t = res.textures[i] || {};
        const urls = [t.top, t.side];
        for (let s = 0; s < 2; s++) {
          const url = urls[s]; if (!url) continue;
          const k = i * 2 + s; const px = (k % SM_COLS) * SM_TILE, py = Math.floor(k / SM_COLS) * SM_TILE;
          jobs.push(new Promise<void>((resolve) => { const im = new Image(); im.onload = () => { try { c2.drawImage(im, px, py, SM_TILE, SM_TILE); } catch { /* ignore */ } resolve(); }; im.onerror = () => resolve(); im.src = url; }));
        }
      }
      await Promise.all(jobs);
      smAtlas = cv; smRows = rows;
    } catch { /* 没贴图就继续用群系配色 */ }
    finally { smLoading = null; }
  })();
  return smLoading;
}
function uploadSeedTexture() {
  if (!gl || !smAtlas) return;
  if (!smGlTex) smGlTex = gl.createTexture();
  gl.bindTexture(gl.TEXTURE_2D, smGlTex);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, smAtlas);
  gl.generateMipmap(gl.TEXTURE_2D);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.bindTexture(gl.TEXTURE_2D, null);
}
function ensureGl() {
  if (gl || glReady.value) return;
  const cv = glcanvas.value;
  if (!cv) return;
  try {
    const ctx = cv.getContext('webgl2', { antialias: true, alpha: false });
    if (!ctx) { glError.value = '当前环境不支持 WebGL2，3D 视图不可用'; return; }
    gl = ctx;
    const vs = `#version 300 es
      in vec3 aPos; in vec3 aCol; in vec3 aNrm; in vec2 aTile;
      uniform mat4 uProj; uniform mat4 uView;
      out vec3 vCol; out vec3 vNrm; out vec3 vPos; flat out vec2 vTile;
      void main() { gl_Position = uProj * uView * vec4(aPos, 1.0); vCol = aCol; vNrm = aNrm; vPos = aPos; vTile = aTile; }`;
    const fs = `#version 300 es
      precision highp float;
      in vec3 vCol; in vec3 vNrm; in vec3 vPos; flat in vec2 vTile;
      uniform vec3 uCam; uniform float uSpan; uniform float uCell; uniform vec2 uGrid; uniform sampler2D uTex; uniform float uUseTex;
      out vec4 outColor;
      void main() {
        float d = max(dot(normalize(vNrm), normalize(vec3(0.45, 0.85, 0.3))), 0.0);
        float light = 0.58 + 0.55 * d;
        vec3 base;
        if (uUseTex > 0.5) {
          vec4 tx = texture(uTex, (vTile + fract(vPos.xz / uCell)) / uGrid);
          if (tx.a < 0.12) discard;
          base = tx.rgb * vCol * light;
        } else {
          base = vCol * light;
        }
        float dist = length(vPos - uCam);
        float fog = clamp((dist - uSpan * 0.30) / (uSpan * 0.95), 0.0, 1.0);
        vec3 c = mix(base, vec3(0.69, 0.80, 0.92), fog * 0.8);
        outColor = vec4(c, 1.0);
      }`;
    const compile = (type: number, src: string) => {
      const s = ctx.createShader(type)!; ctx.shaderSource(s, src); ctx.compileShader(s);
      if (!ctx.getShaderParameter(s, ctx.COMPILE_STATUS)) throw new Error(ctx.getShaderInfoLog(s) || 'shader error');
      return s;
    };
    const p = ctx.createProgram()!;
    ctx.attachShader(p, compile(ctx.VERTEX_SHADER, vs));
    ctx.attachShader(p, compile(ctx.FRAGMENT_SHADER, fs));
    ctx.bindAttribLocation(p, 0, 'aPos'); ctx.bindAttribLocation(p, 1, 'aCol'); ctx.bindAttribLocation(p, 2, 'aNrm'); ctx.bindAttribLocation(p, 3, 'aTile');
    ctx.linkProgram(p);
    if (!ctx.getProgramParameter(p, ctx.LINK_STATUS)) throw new Error(ctx.getProgramInfoLog(p) || 'link error');
    prog = p;
    vao = ctx.createVertexArray();
    posBuf = ctx.createBuffer(); colBuf = ctx.createBuffer(); nrmBuf = ctx.createBuffer(); idxBuf = ctx.createBuffer(); smUV = ctx.createBuffer();
    ctx.bindVertexArray(vao);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, posBuf); ctx.enableVertexAttribArray(0); ctx.vertexAttribPointer(0, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, colBuf); ctx.enableVertexAttribArray(1); ctx.vertexAttribPointer(1, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, nrmBuf); ctx.enableVertexAttribArray(2); ctx.vertexAttribPointer(2, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, smUV); ctx.enableVertexAttribArray(3); ctx.vertexAttribPointer(3, 2, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, idxBuf);
    ctx.bindVertexArray(null);
    ctx.enable(ctx.DEPTH_TEST);
    ctx.disable(ctx.CULL_FACE);
    glReady.value = true;
    resizeGl();
    if (typeof ResizeObserver !== 'undefined' && cv.parentElement) {
      const ro = new ResizeObserver(() => resizeGl()); ro.observe(cv.parentElement);
    }
  } catch (e: any) { glError.value = e.message || String(e); gl = null; }
}

function resizeGl() {
  const cv = glcanvas.value; if (!cv || !gl) return;
  const r = cv.parentElement!.getBoundingClientRect();
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const w = Math.max(1, Math.round(r.width * dpr)), h = Math.max(1, Math.round(r.height * dpr));
  if (cv.width !== w || cv.height !== h) { cv.width = w; cv.height = h; }
}

function decodeB64(s: string): Uint8Array {
  const bin = atob(s); const a = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) a[i] = bin.charCodeAt(i);
  return a;
}

let meshSpan = 1;
function buildMesh() {
  const r = result.value;
  if (!gl || !prog || !r || !r.heights) return;
  const N: number = r.cells || 256;
  const scaleV: number = r.scale || 16;
  let heights: Uint8Array;
  try { heights = decodeB64(r.heights); } catch { return; }
  if (heights.length < N * N) return;
  const exag = Math.max(1, scaleV * 0.4);          // 竖向夸张（已调低，配合平滑后的高度更自然）
  const half = (N / 2) * scaleV;
  const pos = new Float32Array(N * N * 3);
  const col = new Float32Array(N * N * 3);
  const nrm = new Float32Array(N * N * 3);
  const tiles = new Float32Array(N * N * 2);
  const useTex = !!(smAtlas && smGlTex);
  const hAt = (x: number, z: number) => heights[z * N + x] * exag;
  for (let z = 0; z < N; z++) {
    for (let x = 0; x < N; x++) {
      const i = z * N + x;
      pos[i * 3] = x * scaleV - half;
      pos[i * 3 + 1] = hAt(x, z);
      pos[i * 3 + 2] = z * scaleV - half;
      if (colorsRGBA && colorsRGBA.length >= (i + 1) * 4) {
        col[i * 3] = colorsRGBA[i * 4] / 255; col[i * 3 + 1] = colorsRGBA[i * 4 + 1] / 255; col[i * 3 + 2] = colorsRGBA[i * 4 + 2] / 255;
      } else { col[i * 3] = 0.45; col[i * 3 + 1] = 0.6; col[i * 3 + 2] = 0.35; }
      if (useTex && colorsRGBA) {
        // 官方贴图图集顺序：0 草方块 1 泥土 2 石头 3 沙子 4 水 5 雪 6 沙砾 7 砂岩 8 橡树叶 9 冰 10 陶瓦 11 菌丝 12 灰化土 13 泥 14 苔藓 15 深板岩
        const e = heights[i], rr = colorsRGBA[i * 4], gg = colorsRGBA[i * 4 + 1], bb = colorsRGBA[i * 4 + 2];
        let kind = 0;
        if (e <= 56) kind = 4;
        else if (e <= 63) kind = 3;
        else if (rr > 200 && gg > 205 && bb > 210) kind = 5;
        else if (rr > 180 && gg > 150 && bb < 150) kind = 3;
        else if (e >= 100) kind = 2;
        else if (e >= 92) kind = 6;
        const tile = kind * 2;
        tiles[i * 2] = (tile % SM_COLS); tiles[i * 2 + 1] = Math.floor(tile / SM_COLS);
        // 草方块顶面 / 水是灰度贴图，用群系颜色染色；其它方块（石头、沙子、雪…）用原色
        if (kind !== 0 && kind !== 4) { col[i * 3] = 1; col[i * 3 + 1] = 1; col[i * 3 + 2] = 1; }
        else { col[i * 3] = Math.min(1, col[i * 3] * 1.25); col[i * 3 + 1] = Math.min(1, col[i * 3 + 1] * 1.25); col[i * 3 + 2] = Math.min(1, col[i * 3 + 2] * 1.25); }
      }
      const hl = hAt(Math.max(0, x - 1), z), hr = hAt(Math.min(N - 1, x + 1), z);
      const hu = hAt(x, Math.max(0, z - 1)), hd = hAt(x, Math.min(N - 1, z + 1));
      let nx = hl - hr, ny = 2 * scaleV, nz = hu - hd;
      const len = Math.hypot(nx, ny, nz) || 1;
      nrm[i * 3] = nx / len; nrm[i * 3 + 1] = ny / len; nrm[i * 3 + 2] = nz / len;
    }
  }
  const idx = new Uint32Array((N - 1) * (N - 1) * 6);
  let k = 0;
  for (let z = 0; z < N - 1; z++) {
    for (let x = 0; x < N - 1; x++) {
      const a = z * N + x, b = a + 1, c = a + N, d = c + 1;
      idx[k++] = a; idx[k++] = c; idx[k++] = b; idx[k++] = b; idx[k++] = c; idx[k++] = d;
    }
  }
  const ctx = gl;
  ctx.bindVertexArray(vao);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, posBuf); ctx.bufferData(ctx.ARRAY_BUFFER, pos, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, colBuf); ctx.bufferData(ctx.ARRAY_BUFFER, col, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, nrmBuf); ctx.bufferData(ctx.ARRAY_BUFFER, nrm, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, smUV); ctx.bufferData(ctx.ARRAY_BUFFER, tiles, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, idxBuf); ctx.bufferData(ctx.ELEMENT_ARRAY_BUFFER, idx, ctx.STATIC_DRAW);
  ctx.bindVertexArray(null);
  meshIndexCount = idx.length; meshN = N; meshSpan = N * scaleV;
  camHeight.value = '—';
}

function resetCamera() {
  if (!result.value) return;
  const span = result.value.span || meshSpan;
  camX = 0; camZ = span * 0.42; yaw = 0;
  let maxH = 0;
  try { const hs = decodeB64(result.value.heights); for (let i = 0; i < hs.length; i += 7) if (hs[i] > maxH) maxH = hs[i]; } catch { /* ignore */ }
  camY = maxH * Math.max(1, (result.value.scale || 16) * 0.5) + span * 0.12;
  pitch = -0.38;
  speedMul.value = 1;
  updateCamHud();
}
function updateCamHud() { camHeight.value = Math.round(camY).toString(); }

function startLoop() {
  if (raf) return;
  lastT = 0;
  if (!attatched) {
    window.addEventListener('keydown', onKeyDown);
    window.addEventListener('keyup', onKeyUp);
    window.addEventListener('blur', onBlur);
    document.addEventListener('pointerlockchange', onPlc);
    attatched = true;
  }
  raf = requestAnimationFrame(frame);
}
function stopLoop() {
  if (raf) cancelAnimationFrame(raf); raf = 0;
  if (attatched) {
    window.removeEventListener('keydown', onKeyDown);
    window.removeEventListener('keyup', onKeyUp);
    window.removeEventListener('blur', onBlur);
    document.removeEventListener('pointerlockchange', onPlc);
    attatched = false;
  }
  keys.clear();
}

function onPlc() { pointerLocked.value = document.pointerLockElement === glcanvas.value; }
function onBlur() { keys.clear(); dragging = false; }

function typingTarget(t: EventTarget | null): boolean {
  const el = t as HTMLElement | null;
  if (!el || !el.tagName) return false;
  return ['INPUT', 'TEXTAREA', 'SELECT'].includes(el.tagName) || el.isContentEditable;
}
function onKeyDown(e: KeyboardEvent) {
  if (view.value !== '3d' || typingTarget(e.target)) return;
  if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'Space', 'ShiftLeft', 'ShiftRight', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(e.code)) {
    keys.add(e.code);
    e.preventDefault();
  }
}
function onKeyUp(e: KeyboardEvent) { keys.delete(e.code); }

function onGlDown(ev: MouseEvent) {
  if (ev.button !== 0) return;
  const cv = glcanvas.value; if (!cv) return;
  dragging = true; lastMouse = { x: ev.clientX, y: ev.clientY };
  try { cv.requestPointerLock(); } catch { /* 不支持指针锁定就退回到拖动转视角 */ }
}
function onGlMove(ev: MouseEvent) {
  if (view.value !== '3d') return;
  if (document.pointerLockElement === glcanvas.value) {
    yaw += (ev.movementX || 0) * 0.0022;
    pitch = Math.max(-1.45, Math.min(1.45, pitch - (ev.movementY || 0) * 0.0022));
  } else if (dragging) {
    yaw += (ev.clientX - lastMouse.x) * 0.004;
    pitch = Math.max(-1.45, Math.min(1.45, pitch - (ev.clientY - lastMouse.y) * 0.004));
    lastMouse = { x: ev.clientX, y: ev.clientY };
  }
}
function onGlUp() { dragging = false; }

function onWheel3d(ev: WheelEvent) {
  speedMul.value = Math.max(0.25, Math.min(8, speedMul.value * (ev.deltaY < 0 ? 1.15 : 0.87)));
}

function updateCamera(dt: number) {
  const span = result.value?.span || meshSpan || 1024;
  const speed = (span / 14) * speedMul.value;
  let f = 0, rgt = 0, up = 0;
  if (keys.has('KeyW') || keys.has('ArrowUp')) f += 1;
  if (keys.has('KeyS') || keys.has('ArrowDown')) f -= 1;
  if (keys.has('KeyD') || keys.has('ArrowRight')) rgt += 1;
  if (keys.has('KeyA') || keys.has('ArrowLeft')) rgt -= 1;
  if (keys.has('Space')) up += 1;
  if (keys.has('ShiftLeft') || keys.has('ShiftRight')) up -= 1;
  if (!f && !rgt && !up) return;
  const cy = Math.cos(yaw), sy = Math.sin(yaw), cp = Math.cos(pitch), sp = Math.sin(pitch);
  const fx = sy * cp, fy = sp, fz = -cy * cp;
  const rx = cy, rz = sy;
  camX += (fx * f + rx * rgt) * speed * dt;
  camY += (fy * f + up) * speed * dt;
  camZ += (fz * f + rz * rgt) * speed * dt;
  camY = Math.max(-200, Math.min(20000, camY));
}

// ---- 4×4 矩阵（列主序） ----
function perspective(fov: number, aspect: number, near: number, far: number): Float32Array {
  const f = 1 / Math.tan(fov / 2), nf = 1 / (near - far);
  return new Float32Array([f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) * nf, -1, 0, 0, 2 * far * near * nf, 0]);
}
function lookAt(ex: number, ey: number, ez: number, cx: number, cy: number, cz: number, ux: number, uy: number, uz: number): Float32Array {
  let zx = ex - cx, zy = ey - cy, zz = ez - cz;
  let l = Math.hypot(zx, zy, zz) || 1; zx /= l; zy /= l; zz /= l;
  let xx = uy * zz - uz * zy, xy = uz * zx - ux * zz, xz = ux * zy - uy * zx;
  l = Math.hypot(xx, xy, xz) || 1; xx /= l; xy /= l; xz /= l;
  const yx = zy * xz - zz * xy, yy = zz * xx - zx * xz, yz = zx * xy - zy * xx;
  return new Float32Array([
    xx, yx, zx, 0, xy, yy, zy, 0, xz, yz, zz, 0,
    -(xx * ex + xy * ey + xz * ez), -(yx * ex + yy * ey + yz * ez), -(zx * ex + zy * ey + zz * ez), 1,
  ]);
}

function drawGl() {
  const cv = glcanvas.value;
  if (!gl || !prog || !cv || meshIndexCount === 0) return;
  resizeGl();
  gl.viewport(0, 0, cv.width, cv.height);
  gl.clearColor(0.69, 0.80, 0.92, 1);
  gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
  const aspect = cv.width / Math.max(1, cv.height);
  const span = meshSpan || 1024;
  const proj = perspective(Math.PI / 3, aspect, Math.max(1, span / 500), Math.max(6000, span * 4));
  const cy = Math.cos(yaw), sy = Math.sin(yaw), cp = Math.cos(pitch), sp = Math.sin(pitch);
  const fx = sy * cp, fy = sp, fz = -cy * cp;
  const viewM = lookAt(camX, camY, camZ, camX + fx, camY + fy, camZ + fz, 0, 1, 0);
  gl.useProgram(prog);
  gl.uniformMatrix4fv(gl.getUniformLocation(prog, 'uProj'), false, proj);
  gl.uniformMatrix4fv(gl.getUniformLocation(prog, 'uView'), false, viewM);
  gl.uniform3f(gl.getUniformLocation(prog, 'uCam'), camX, camY, camZ);
  gl.uniform1f(gl.getUniformLocation(prog, 'uSpan'), span);
  gl.uniform1f(gl.getUniformLocation(prog, 'uCell'), (result.value?.scale || 16));
  gl.uniform2f(gl.getUniformLocation(prog, 'uGrid'), SM_COLS, smRows);
  if (smGlTex) { gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, smGlTex); gl.uniform1i(gl.getUniformLocation(prog, 'uTex'), 0); }
  gl.uniform1f(gl.getUniformLocation(prog, 'uUseTex'), smGlTex && smAtlas ? 1 : 0);
  gl.bindVertexArray(vao);
  gl.drawElements(gl.TRIANGLES, meshIndexCount, gl.UNSIGNED_INT, 0);
  gl.bindVertexArray(null);
}

let hudTick = 0;
function frame(t: number) {
  raf = requestAnimationFrame(frame);
  const dt = lastT ? Math.min(0.05, (t - lastT) / 1000) : 0;
  lastT = t;
  updateCamera(dt);
  drawGl();
  if (++hudTick % 12 === 0) updateCamHud();
}

function onVersionChange() { render(); }

let mounted = false;
onMounted(async () => {
  window.addEventListener('mousemove', onGlMove);
  window.addEventListener('mouseup', onGlUp);
  try {
    meta.value = await invoke('seedmap.meta');
    if (!meta.value.available) { renderError.value = 'cubiomes.dll 不可用：' + (meta.value.error || '未找到原生库'); return; }
    const instVersion = state.info?.instances?.instances?.find((i: any) => i.name === state.info?.selectedInstance)?.versionId || '';
    const vs = meta.value.versions || [];
    let match = pickVersion(vs, instVersion);
    if (!instVersion && vs.length) match = vs[vs.length - 1];   // 还没选实例时默认最新版（26.4），不要退回 b1.7
    mc.value = match?.mc ?? vs[0]?.mc ?? 0;
    if (instVersion && match && match.name !== instVersion) {
      versionNote.value = `cubiomes 数据最高支持 ${match.name}，已按最接近的 ${match.name} 生成（实例为 ${instVersion}）`;
    }
    try {
      if (state.info?.selectedInstance) {
        const d = await invoke<any>('instances.detail', { name: state.info.selectedInstance });
        if (d.worlds?.length) seed.value = String(d.worlds[0].seed);
      }
    } catch { /* ignore */ }
    scale.value = 16;
    mounted = true;
    selectDefault();
  } catch (e: any) { renderError.value = e.message; }
});
onUnmounted(() => {
  stopLoop();
  window.removeEventListener('mousemove', onGlMove);
  window.removeEventListener('mouseup', onGlUp);
  window.clearTimeout(wheelTimer);
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.controls { padding: 12px 14px; display: flex; flex-direction: column; gap: 10px; }
.ctrl-row { display: flex; align-items: flex-end; gap: 10px; flex-wrap: wrap; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.check { display: inline-flex; align-items: center; gap: 6px; font-size: 12.5px; color: var(--text-2); cursor: pointer; }
.dim-tabs { display: inline-flex; background: var(--surface-3); border-radius: 10px; padding: 2px; }
.dim-tab { display: inline-flex; align-items: center; gap: 6px; border: none; background: transparent; color: var(--text-2); padding: 0 14px; height: 30px; border-radius: 8px; cursor: pointer; font-size: 12.5px; font-weight: 500; transition: background var(--dur) var(--ease), color var(--dur) var(--ease); }
.dim-tab.on { background: var(--surface); color: var(--text); box-shadow: var(--shadow-1); font-weight: 600; }
.map-wrap { display: flex; gap: 14px; margin-top: 14px; align-items: flex-start; }
.map-card { flex: 1; min-width: 0; padding: 10px; }
.view-bar { display: flex; align-items: center; gap: 10px; padding: 0 4px 8px; flex-wrap: wrap; }
.view-tabs { display: inline-flex; background: var(--surface-3); border-radius: 9px; padding: 2px; flex: none; }
.view-tab { display: inline-flex; align-items: center; gap: 5px; height: 28px; padding: 0 11px; border: none; border-radius: 7px; background: transparent; color: var(--text-2); font-size: 12px; font-weight: 500; cursor: pointer; transition: background var(--dur) var(--ease), color var(--dur) var(--ease); }
.view-tab.on { background: var(--surface); color: var(--text); box-shadow: var(--shadow-1); font-weight: 600; }
.map-stage { position: relative; width: 100%; aspect-ratio: 1 / 1; max-height: calc(100vh - 300px); border-radius: 10px; overflow: hidden; background: var(--surface-2); cursor: crosshair; }
.map-img { width: 100%; height: 100%; object-fit: contain; image-rendering: pixelated; display: block; user-select: none; }
.map-placeholder { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; color: var(--text-3); font-size: 12.5px; text-align: center; padding: 20px; }
.struct-pin { position: absolute; transform: translate(-50%, -50%); z-index: 2; pointer-events: auto; filter: drop-shadow(0 1px 2px rgba(0,0,0,0.35)); transition: transform var(--dur-fast) var(--ease); }
.struct-pin:hover { transform: translate(-50%, -50%) scale(1.3); z-index: 5; }
.spawn-pin { position: absolute; transform: translate(-50%, -50%); display: flex; align-items: center; gap: 3px; z-index: 3; pointer-events: none; }
.spawn-dot { width: 9px; height: 9px; border-radius: 50%; background: #fff; border: 2px solid #e5484d; box-shadow: 0 0 0 2px rgba(0,0,0,0.25); }
.spawn-label { font-size: 10px; font-weight: 600; color: #fff; background: rgba(0,0,0,0.55); padding: 1px 5px; border-radius: 4px; }
.map-busy { position: absolute; top: 10px; right: 10px; display: flex; align-items: center; gap: 6px; background: var(--surface); border: 1px solid var(--border); border-radius: 999px; padding: 4px 10px; font-size: 11.5px; box-shadow: var(--shadow-2); }
.map-foot { display: flex; gap: 10px; padding: 8px 4px 2px; }
.gl-wrap { cursor: default; background: #b0cceb; }
.gl-canvas { width: 100%; height: 100%; display: block; }
.gl-hint { position: absolute; left: 50%; bottom: 12px; transform: translateX(-50%); display: inline-flex; align-items: center; gap: 6px; padding: 6px 12px; border-radius: 999px; background: rgba(15, 23, 32, 0.62); color: #fff; font-size: 11.5px; white-space: nowrap; pointer-events: none; backdrop-filter: blur(4px); }
.gl-hint.locked { background: rgba(30, 90, 50, 0.72); }
.side { width: 268px; flex: none; display: flex; flex-direction: column; gap: 12px; max-height: calc(100vh - 220px); overflow-y: auto; }
.side-card { padding: 14px; }
.struct-list { display: flex; flex-direction: column; gap: 2px; max-height: 300px; overflow-y: auto; }
.struct-row { display: flex; align-items: center; gap: 8px; padding: 4px 6px; border-radius: 8px; cursor: pointer; font-size: 12.5px; }
.struct-row:hover { background: var(--surface-2); }
.hit-list { display: flex; flex-direction: column; gap: 4px; margin-top: 8px; }
.hit-row { display: flex; align-items: center; gap: 7px; font-size: 12px; }
@media (max-width: 1100px) { .map-wrap { flex-direction: column; } .side { width: 100%; flex-direction: row; flex-wrap: wrap; } .side-card { flex: 1; min-width: 240px; } }
</style>
