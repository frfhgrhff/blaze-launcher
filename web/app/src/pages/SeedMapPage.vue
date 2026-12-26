<template>
  <div class="page seedmap">
    <!-- 紧凑的一行操作区 -->
    <div class="card sm-bar">
      <span class="sm-brand"><Icon name="map" :size="15" /> 种子地图</span>
      <select v-model.number="mc" class="select sm" title="游戏版本" @change="onVersionChange">
        <option v-for="v in meta?.versions || []" :key="v.mc" :value="v.mc">{{ v.name }}</option>
      </select>
      <input v-model="seed" class="input sm num" style="width: 130px" placeholder="世界种子" title="世界种子" @keyup.enter="render" />
      <select v-model.number="scale" class="select sm" title="缩放" @change="render">
        <option v-for="s in meta?.scales || []" :key="s" :value="s">1:{{ s }}</option>
      </select>
      <input v-model.number="centerX" class="input sm num" style="width: 70px" title="中心 X" placeholder="X" @keyup.enter="render" />
      <input v-model.number="centerZ" class="input sm num" style="width: 70px" title="中心 Z" placeholder="Z" @keyup.enter="render" />
      <button class="btn sm" @click="centerAtSpawn" title="把视图移到世界出生点">出生点</button>
      <button class="btn sm" :class="{ soft: scale === 1 }" title="1:1 方块精度：2D 每个像素 = 1 方块，3D 网格每个格子 = 1 方块" @click="setBlockScale">1:1 方块级</button>
      <label class="check tiny"><input type="checkbox" v-model="largeBiomes" @change="render" /> 巨型群系</label>
      <div class="dim-tabs sm">
        <button v-for="d in meta?.dims || []" :key="d.id" class="dim-tab" :class="{ on: dim === d.id }" :title="d.name" @click="setDim(d.id)">
          <Icon :name="d.id === 0 ? 'globe' : d.id === -1 ? 'wind' : 'moon'" :size="13" /> {{ d.name }}
        </button>
      </div>
      <label class="check tiny"><input type="checkbox" v-model="showStructures" @change="render" /> 显示结构</label>
      <span class="tiny muted grow ellipsis" :title="versionNote">{{ statusText }}</span>
      <button class="btn sm primary" :disabled="!ready" @click="render"><Icon name="refresh" :size="13" :class="{ spin: rendering }" /> 重新生成</button>
    </div>

    <div class="map-wrap">
      <div class="card map-card">
        <div class="view-bar">
          <div class="view-tabs">
            <button class="view-tab" :class="{ on: view === '2d' }" @click="setView('2d')"><Icon name="map" :size="13" /> 2D 俯视</button>
            <button class="view-tab" :class="{ on: view === '3d' }" @click="setView('3d')"><Icon name="cube" :size="13" /> 3D 漫游</button>
          </div>
          <span v-if="view === '2d'" class="tiny muted hide-narrow">左键选点 · 右键拖拽框选区域 · 滚轮缩放 · 选好坐标按 <b class="kbd">V</b> 进入该坐标的 3D 视角</span>
          <span v-else class="tiny muted hide-narrow">WASD 移动 · 空格 / E 上升 · Shift / Q 下降 · 鼠标转视角 · <b class="kbd">V</b> 回到选定坐标 · R 重置 · Esc 释放鼠标</span>
          <div class="grow"></div>
          <span v-if="pickedCoord" class="chip accent">坐标 {{ pickedCoord.x }}, {{ pickedCoord.z }}<button class="btn sm ghost" style="height:22px" @click="enter3dAtPicked">V · 3D</button></span>
          <span v-if="view === '3d'" class="tiny muted num">速度 ×{{ speedMul.toFixed(1) }}</span>
          <button class="btn sm" :class="{ soft: sideOpen }" title="展开 / 收起结构列表" @click="sideOpen = !sideOpen"><Icon name="layers" :size="13" /> 结构 / 图层</button>
        </div>

        <!-- 2D 俯视 -->
        <div class="map-stage" ref="stage" v-show="view === '2d'" @click="onMapClick" @wheel.prevent="onWheel2d"
             @mousedown.right.prevent="onRegionDown" @contextmenu.prevent>
          <div class="map-square" ref="mapSquare" :style="squareStyle">
            <img v-if="img" :src="img" class="map-img" alt="群系地图" draggable="false" />
            <div v-else class="map-placeholder">
              <div v-if="rendering" class="row"><Icon name="refresh" :size="16" class="spin" /> 正在计算群系…</div>
              <div v-else>{{ renderError || '调整参数后点「重新生成」' }}</div>
            </div>
            <template v-if="img && showStructures">
              <div v-for="(s, i) in shownHits" :key="i" class="struct-pin"
                   :style="{ left: pctX(s.x) + '%', top: pctZ(s.z) + '%' }"
                   :title="nameOf(s.type) + '  X ' + s.x + '  Z ' + s.z">
                <StructureIcon :type="s.type" :size="pinSize" :src="structureIcons[String(s.type)]" :label="nameOf(s.type)" />
              </div>
              <div v-if="result?.spawn" class="spawn-pin" :style="{ left: pctX(result.spawn.x) + '%', top: pctZ(result.spawn.z) + '%' }" title="世界出生点">
                <span class="spawn-dot"></span><span class="spawn-label">出生点</span>
              </div>
            </template>
            <!-- 选点标记 -->
            <div v-if="pickedCoord" class="pick-pin" :style="{ left: pctX(pickedCoord.x) + '%', top: pctZ(pickedCoord.z) + '%' }">
              <span class="pick-dot"></span><span class="pick-tag">V · {{ pickedCoord.x }}, {{ pickedCoord.z }}</span>
            </div>
            <!-- 右键框选的区域 -->
            <div v-if="regionDrag.active || regionInfo" class="region-rect" :style="regionRectStyle"></div>
            <div v-if="rendering && img" class="map-busy"><Icon name="refresh" :size="14" class="spin" /> 正在计算…</div>
          </div>
        </div>

        <!-- 3D 漫游 -->
        <div class="map-stage gl-wrap" ref="glStage" v-show="view === '3d'" @wheel.prevent="onWheel3d">
          <canvas ref="glcanvas" class="gl-canvas" @mousedown="onGlDown"></canvas>
          <div v-if="!glReady" class="map-placeholder">
            <div v-if="!result">先生成一张地图，再切到 3D</div>
            <div v-else-if="rendering">正在计算群系…</div>
            <div v-else>{{ glError || '当前环境不支持 WebGL2' }}</div>
          </div>
          <div v-if="glReady" class="gl-hud tiny num"><b>{{ facing }}</b> · X {{ camHudX }} · Z {{ camHudZ }} · 高度 {{ camHudY }}</div>
          <div v-if="glReady && !pointerLocked" class="gl-hint"><Icon name="mouse-pointer" :size="13" /> 点击画面开始漫游 · WASD · 空格 / E 升 · Shift / Q 降 · V 到选定坐标 · R 重置</div>
          <div v-if="pointerLocked" class="gl-hint locked"><Icon name="check" :size="13" /> 鼠标已锁定 · Esc 释放 · V 到选定坐标 · R 重置</div>
        </div>

        <div v-if="versionNote" class="tiny muted" style="padding: 4px 4px 0; color: var(--warn)">{{ versionNote }}</div>
        <div class="map-foot tiny muted">
          <span>范围 {{ result?.span || '—' }} × {{ result?.span || '—' }} 方块 · 左上角 ({{ result?.left ?? '—' }}, {{ result?.top ?? '—' }}) · 滚轮以鼠标为中心缩放</span>
          <span class="grow"></span>
          <span v-if="view === '2d'">右键拖拽框选 → 区域分析（真实规模 / 结构预览）</span>
          <span v-else>{{ result?.heightsApprox ? '3D 高度来自 cubiomes 地表密度噪声（近似真实地形，非逐方块生成）' : '3D 高度是按群系估算的示意地形' }}</span>
        </div>
      </div>

      <!-- 右键框选后的区域分析 -->
      <div v-if="regionInfo" class="card analysis">
        <div class="row" style="gap: 8px; align-items: center">
          <div class="section-title grow"><Icon name="search" :size="15" /> 区域分析</div>
          <button class="icon-btn" title="关闭" @click="closeRegion"><Icon name="x" :size="14" /></button>
        </div>
        <div class="tiny muted" style="margin: 4px 0 8px; line-height: 1.65">
          X {{ regionInfo.x0 }} … {{ regionInfo.x1 }} · Z {{ regionInfo.z0 }} … {{ regionInfo.z1 }}
        </div>
        <div class="ana-scale">
          <div><span class="ana-big num">{{ regionInfo.w }}</span><span class="tiny muted"> × </span><span class="ana-big num">{{ regionInfo.d }}</span><span class="tiny muted"> 方块</span></div>
          <div class="tiny muted">{{ regionInfo.chunksX }} × {{ regionInfo.chunksZ }} = {{ regionInfo.chunks }} 个区块 · 地图上 {{ regionInfo.pxW }} × {{ regionInfo.pxD }} 像素</div>
        </div>
        <div class="section-title" style="margin-top: 10px; font-size: 12.5px"><Icon name="flag" :size="14" /> 内部结构（{{ regionInfo.structures.length }}）</div>
        <div v-if="regionInfo.structures.length" class="ana-structs">
          <div v-for="(s, i) in regionInfo.structures.slice(0, 12)" :key="i" class="hit-row">
            <StructureIcon :type="s.type" :size="18" :src="structureIcons[String(s.type)]" />
            <span class="grow ellipsis">{{ nameOf(s.type) }}</span>
            <span class="tiny muted num">{{ s.x }}, {{ s.z }}</span>
          </div>
          <div v-if="regionInfo.structures.length > 12" class="tiny muted">…还有 {{ regionInfo.structures.length - 12 }} 个</div>
        </div>
        <div v-else class="tiny muted" style="margin-top: 4px">框选范围内没有当前已勾选的结构（可展开「结构 / 图层」勾选更多类型）。</div>
        <div class="tiny muted" style="margin-top: 10px; line-height: 1.7">
          矿石统计 / 宝箱战利品需要真实存档数据；纯种子估算无法给出可靠结果（不编造数据）。真实方块级统计请到 <button class="btn sm ghost" style="height: 24px; padding: 0 6px" @click="navigate('chunk')">区块编辑 → 分析选区</button>（导入存档后点「分析矿石与战利品」）。
        </div>
      </div>

      <!-- 结构列表抽屉（浮在地图上，不再挤占地图宽度） -->
      <aside class="side" :class="{ open: sideOpen }">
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
              <StructureIcon :type="st.type" :size="24" :src="structureIcons[String(st.type)]" />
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
              <StructureIcon :type="h.type" :size="20" :src="structureIcons[String(h.type)]" />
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
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import StructureIcon from '../components/StructureIcon.vue';
import { invoke } from '../bridge';
import { state, toast, navigate } from '../store';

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
const structureIcons = ref<Record<string, string>>({});
const stage = ref<HTMLElement | null>(null);
const mapSquare = ref<HTMLElement | null>(null);
const glStage = ref<HTMLElement | null>(null);
const sideOpen = ref(false);
const pickedCoord = ref<{ x: number; z: number } | null>(null);
const regionInfo = ref<any>(null);
const regionDrag = reactive({ active: false, sx: 0, sy: 0, x: 0, y: 0 });
const squareSize = ref(0);
const squareStyle = computed(() => { const s = squareSize.value; return s ? { width: s + 'px', height: s + 'px' } : {}; });
let jumpOn3dReady = false;
let mapResizeObs: ResizeObserver | null = null;
function layoutMapSquare() {
  const el = stage.value; if (!el) return;
  const w = el.clientWidth, h = el.clientHeight;
  if (w > 0 && h > 0) squareSize.value = Math.max(1, Math.floor(Math.min(w, h)));
}
function mapRect(): DOMRect { return (mapSquare.value || stage.value)!.getBoundingClientRect(); }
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
      // 颜色网格来自 PNG（按群系着色）。解码完成后（成功或失败）才重建 3D 网格：
      // 之前这里先 buildMesh 一次、onload 里再 build 一次，第一次拿到的是上一张地图的配色 / 材质判定。
      const im = new Image();
      const rebuild = () => {
        if (!mounted || seq !== renderSeq || view.value !== '3d') return;
        nextTick(() => { ensureGl(); if (gl) uploadSeedTexture(); buildMesh(); resetCamera(); });
      };
      im.onload = () => {
        try {
          const cv = document.createElement('canvas'); cv.width = res.cells; cv.height = res.cells;
          const c2 = cv.getContext('2d')!; c2.drawImage(im, 0, 0);
          colorsRGBA = c2.getImageData(0, 0, res.cells, res.cells).data;
        } catch { colorsRGBA = null; }
        rebuild();
      };
      im.onerror = () => { colorsRGBA = null; rebuild(); };
      im.src = res.dataUrl;
      centerX.value = res.left + Math.floor(res.span / 2); centerZ.value = res.top + Math.floor(res.span / 2);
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
  const rect = mapRect();
  const fx = (ev.clientX - rect.left) / rect.width;
  const fz = (ev.clientY - rect.top) / rect.height;
  if (fx < 0 || fx > 1 || fz < 0 || fz > 1) return;
  if (ev.button === 2) return;
  pickedCoord.value = { x: Math.round(r.left + fx * r.span), z: Math.round(r.top + fz * r.span) };
  centerX.value = Math.round(r.left + fx * r.span);
  centerZ.value = Math.round(r.top + fz * r.span);
  render();
}

// ---------------- 选点 → 按 V 进入该坐标的 3D 视角 ----------------
function jumpCameraToPicked() {
  const r = result.value, pc = pickedCoord.value;
  if (!r || !pc || !gl) return;
  const N = r.cells || 256, scaleV = r.scale || 16, exag = Math.max(1, scaleV * 0.4);
  let h = 64;
  try {
    const hs = decodeB64(r.heights);
    const fx = Math.min(0.9999, Math.max(0, (pc.x - r.left) / r.span));
    const fz = Math.min(0.9999, Math.max(0, (pc.z - r.top) / r.span));
    const ix = Math.floor(fx * N), iz = Math.floor(fz * N);
    if (hs.length >= (iz + 1) * N + ix + 1) h = hs[iz * N + ix];
  } catch { /* ignore */ }
  const cx = r.left + r.span / 2, cz = r.top + r.span / 2;
  camX = pc.x - cx; camZ = pc.z - cz; camY = h * exag + Math.max(6, exag * 1.5);
  yaw = 0; pitch = -0.28; speedMul.value = 1; fly = null;
  updateCamHud();
  toast(`已进入 (${pc.x}, ${pc.z}) 的 3D 视角 · 估算高度约 ${h} 格`, 'info', 2600);
}
function enter3dAtPicked() {
  if (!pickedCoord.value || !result.value) { toast('先在 2D 地图上左键选一个坐标', 'info'); return; }
  if (view.value === '3d') { jumpCameraToPicked(); return; }
  jumpOn3dReady = true;
  setView('3d');
}
function onMapKey(e: KeyboardEvent) {
  if (e.code === 'KeyV' && !typingTarget(e.target) && pickedCoord.value && result.value && (view.value === '2d' || view.value === '3d')) {
    e.preventDefault(); enter3dAtPicked();
  }
}

// ---------------- 右键拖拽框选区域 → 区域分析 ----------------
function regionPoint(ev: MouseEvent) {
  const rect = mapRect();
  return { fx: Math.min(1, Math.max(0, (ev.clientX - rect.left) / rect.width)), fy: Math.min(1, Math.max(0, (ev.clientY - rect.top) / rect.height)) };
}
function onRegionDown(ev: MouseEvent) {
  if (view.value !== '2d' || !result.value || !mapSquare.value) return;
  const p = regionPoint(ev);
  regionDrag.active = true; regionDrag.sx = p.fx; regionDrag.sy = p.fy; regionDrag.x = p.fx; regionDrag.y = p.fy;
  regionInfo.value = null;
  window.addEventListener('mousemove', onRegionMove);
  window.addEventListener('mouseup', onRegionUp);
}
function onRegionMove(ev: MouseEvent) {
  if (!regionDrag.active) return;
  const p = regionPoint(ev); regionDrag.x = p.fx; regionDrag.y = p.fy;
}
function onRegionUp(ev: MouseEvent) {
  if (!regionDrag.active) return;
  regionDrag.active = false;
  window.removeEventListener('mousemove', onRegionMove);
  window.removeEventListener('mouseup', onRegionUp);
  const r = result.value; if (!r) return;
  const fx0 = Math.min(regionDrag.sx, regionDrag.x), fx1 = Math.max(regionDrag.sx, regionDrag.x);
  const fy0 = Math.min(regionDrag.sy, regionDrag.y), fy1 = Math.max(regionDrag.sy, regionDrag.y);
  if ((fx1 - fx0) * r.span < 4 || (fy1 - fy0) * r.span < 4) return;
  const x0 = Math.max(r.left, Math.floor(r.left + fx0 * r.span)), x1 = Math.min(r.left + r.span, Math.ceil(r.left + fx1 * r.span));
  const z0 = Math.max(r.top, Math.floor(r.top + fy0 * r.span)), z1 = Math.min(r.top + r.span, Math.ceil(r.top + fy1 * r.span));
  const w = Math.max(0, x1 - x0), d = Math.max(0, z1 - z0);
  if (w < 1 || d < 1) return;
  const structs = (r.structures || []).filter((s: any) => visibleTypes.value.includes(s.type) && s.x >= x0 && s.x <= x1 && s.z >= z0 && s.z <= z1)
    .slice().sort((a: any, b: any) => a.type - b.type || a.x - b.x);
  regionInfo.value = {
    x0, x1, z0, z1, w, d, fx0, fy0, fx1, fy1,
    pxW: Math.max(1, Math.round((fx1 - fx0) * (squareSize.value || 630))), pxD: Math.max(1, Math.round((fy1 - fy0) * (squareSize.value || 630))),
    chunksX: Math.ceil(w / 16), chunksZ: Math.ceil(d / 16), chunks: Math.ceil(w / 16) * Math.ceil(d / 16), structures: structs,
  };
}
function closeRegion() { regionInfo.value = null; }
async function setBlockScale() {
  if (rendering.value) return;
  if (pickedCoord.value) { centerX.value = pickedCoord.value.x; centerZ.value = pickedCoord.value.z; }
  if (scale.value === 1) { await render(); return; }
  scale.value = 1; await render();
  toast('已切换到 1:1 方块级：2D 像素 = 1 方块，3D 网格每格 = 1 方块（高度为 1:4 噪声采样展开）', 'info', 4000);
}
const regionRectStyle = computed(() => {
  if (regionDrag.active) {
    const x0 = Math.min(regionDrag.sx, regionDrag.x), x1 = Math.max(regionDrag.sx, regionDrag.x);
    const y0 = Math.min(regionDrag.sy, regionDrag.y), y1 = Math.max(regionDrag.sy, regionDrag.y);
    return { left: x0 * 100 + '%', top: y0 * 100 + '%', width: (x1 - x0) * 100 + '%', height: (y1 - y0) * 100 + '%' };
  }
  const ri = regionInfo.value; if (!ri) return {};
  return { left: ri.fx0 * 100 + '%', top: ri.fy0 * 100 + '%', width: (ri.fx1 - ri.fx0) * 100 + '%', height: (ri.fy1 - ri.fy0) * 100 + '%' };
});

let wheelTimer = 0;
function onWheel2d(ev: WheelEvent) {
  const r = result.value;
  const scales: number[] = meta.value?.scales || [1, 4, 16, 64, 256];
  if (!r || !stage.value) return;
  // 以当前（可能已排队但尚未渲染的）scale 为基准，快速连续滚轮也能连续缩放多档
  const idx = scales.indexOf(Number(scale.value));
  if (idx < 0) return;
  const nextIdx = Math.min(scales.length - 1, Math.max(0, idx + (ev.deltaY > 0 ? 1 : -1)));
  if (nextIdx === idx) return;
  const next = scales[nextIdx];
  const rect = mapRect();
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
const camHudX = ref(0), camHudY = ref(0), camHudZ = ref(0);
const facing = ref('北');
// 与 buildMesh 的竖向夸张保持一致（按群系估算高度乘上这个系数画到世界里）
const EXAG_PER_SCALE = 0.4;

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
      if (jumpOn3dReady) { jumpOn3dReady = false; jumpCameraToPicked(); }
      startLoop();
    });
  } else {
    stopLoop();
    if (document.pointerLockElement === glcanvas.value) document.exitPointerLock();
  }
  nextTick(layoutMapSquare);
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
      uniform vec3 uCam; uniform vec3 uFog; uniform float uSpan; uniform float uCell; uniform vec2 uGrid; uniform sampler2D uTex; uniform float uUseTex;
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
        vec3 c = mix(base, uFog, fog * 0.8);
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
let meshCell = 16;          // 建网格时每格代表的方块数（drawGl 的贴图平铺周期）
let meshOverworld = false;  // 当前网格是否使用了主世界官方贴图
let meshDim = 0;            // 当前网格所属维度：0 主世界 / -1 下界 / 1 末地（决定天空与雾的颜色）
function buildMesh() {
  const r = result.value;
  if (!gl || !prog || !r || !r.heights) return;
  const N: number = r.cells || 256;
  const scaleV: number = r.scale || 16;
  let heights: Uint8Array;
  try { heights = decodeB64(r.heights); } catch { return; }
  if (heights.length < N * N) return;
  const exag = Math.max(1, scaleV * EXAG_PER_SCALE);   // 竖向夸张（与 resetCamera 用同一个系数）
  const half = (N / 2) * scaleV;
  const pos = new Float32Array(N * N * 3);
  const col = new Float32Array(N * N * 3);
  const nrm = new Float32Array(N * N * 3);
  const tiles = new Float32Array(N * N * 2);
  // 官方贴图只用于主世界；下界 / 末地保留群系配色（那里没有草方块与海洋）
  const useTex = !!(smAtlas && smGlTex) && dim.value === 0;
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
      if (useTex && colorsRGBA && colorsRGBA.length >= (i + 1) * 4) {
        // 官方贴图图集顺序：0 草方块 1 泥土 2 石头 3 沙子 4 水 5 雪 6 沙砾 7 砂岩 8 橡树叶 9 冰 10 陶瓦 11 菌丝 12 灰化土 13 泥 14 苔藓 15 深板岩
        // 材质靠「群系颜色 + 估算高度」判断（cubiomes 给了每个格子的群系色，和真实游戏里看地图时一样）：
        //   蓝色主导 → 水（海洋 / 河流，已压到海平面）    很亮的白 → 雪
        //   偏红且绿很少 → 恶地陶瓦                        暖黄 → 沙漠沙子
        //   很高的地方 → 石头 / 沙砾                        其余 → 草方块（用群系色染色）
        const e = heights[i], rr = colorsRGBA[i * 4], gg = colorsRGBA[i * 4 + 1], bb = colorsRGBA[i * 4 + 2];
        const water = bb > rr + 28 && bb >= gg + 6 && rr < 150;
        const snow = rr > 195 && gg > 200 && bb > 205;
        let kind: number;
        if (water) kind = 4;
        else if (snow) kind = 5;
        else if (rr > 150 && gg < 125 && rr > gg + 55 && bb < 105) kind = 10;
        else if (rr > 170 && gg > 120 && bb < 150) kind = 3;
        else if (e >= 120) kind = 2;      // 噪声高度就是近似真实高度：120 格以上多为裸岩
        else if (e >= 110) kind = 6;      // 110~120 格：山脊碎石
        else kind = 0;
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
  meshOverworld = useTex; meshCell = scaleV; meshDim = dim.value;
}

type CamPose = { x: number; y: number; z: number; yaw: number; pitch: number };
let fly: { t0: number; dur: number; from: CamPose; to: CamPose } | null = null;

/** 回到初始俯瞰视角：从南侧上空看向地形中心；animate=true 时用 420ms 缓出过渡（PCL-Living-Fork 的 FlyTo 思路）。 */
function resetCamera(animate = false) {
  if (!result.value) return;
  const span = result.value.span || meshSpan;
  const scaleV = result.value.scale || 16;
  const exag = Math.max(1, scaleV * EXAG_PER_SCALE);
  let maxH = 64, midH = 68;
  try {
    const hs = decodeB64(result.value.heights);
    const N = Math.round(Math.sqrt(hs.length));
    let m = 0;
    for (let i = 0; i < hs.length; i += 7) if (hs[i] > m) m = hs[i];
    maxH = m;
    if (N > 0 && hs.length >= N * N) midH = hs[Math.floor(N / 2) * N + Math.floor(N / 2)];
  } catch { /* ignore */ }
  const to: CamPose = { x: 0, z: span * 0.42, y: maxH * exag + span * 0.10, yaw: 0, pitch: -0.38 };
  // 让视线落在中心地形上，再向下压 ~11°（借鉴 PCL-Living-Fork 的默认俯瞰角度，让地形占满画面而不是只露底部）
  to.pitch = Math.max(-1.15, Math.min(-0.25, (Math.atan2(midH * exag - to.y, Math.abs(to.z)) || -0.38) - 0.19));
  speedMul.value = 1;
  if (!animate) { camX = to.x; camY = to.y; camZ = to.z; yaw = to.yaw; pitch = to.pitch; fly = null; updateCamHud(); return; }
  fly = { t0: performance.now(), dur: 420, from: { x: camX, y: camY, z: camZ, yaw, pitch }, to };
}

function stepFly(now: number): boolean {
  if (!fly) return false;
  const k = Math.min(1, Math.max(0, (now - fly.t0) / fly.dur));
  const e = 1 - Math.pow(1 - k, 3);
  camX = fly.from.x + (fly.to.x - fly.from.x) * e;
  camY = fly.from.y + (fly.to.y - fly.from.y) * e;
  camZ = fly.from.z + (fly.to.z - fly.from.z) * e;
  yaw = fly.from.yaw + (fly.to.yaw - fly.from.yaw) * e;
  pitch = fly.from.pitch + (fly.to.pitch - fly.from.pitch) * e;
  if (k >= 1) fly = null;
  return true;
}

function updateCamHud() {
  const scaleV = result.value?.scale || 16;
  // 显示绝对世界坐标（3D 相机相对当前地图中心）
  const cx0 = result.value ? result.value.left + result.value.span / 2 : 0;
  const cz0 = result.value ? result.value.top + result.value.span / 2 : 0;
  camHudX.value = Math.round(cx0 + camX);
  camHudZ.value = Math.round(cz0 + camZ);
  // 相机高度换算回「方块高度」量级（除以竖向夸张系数），显示为估算高度
  camHudY.value = Math.round(camY / Math.max(1, scaleV * EXAG_PER_SCALE));
  const deg = (((yaw * 180) / Math.PI) % 360 + 360) % 360;
  facing.value = ['北', '东北', '东', '东南', '南', '西南', '西', '西北'][Math.round(deg / 45) % 8];
}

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
  if (e.code === 'KeyR' || e.code === 'Home') {
    // 重置到初始俯瞰视角（带缓出动画）；PCL-Living-Fork 用 N 回正北，这里用更直观的 R / Home
    resetCamera(true);
    e.preventDefault();
    return;
  }
  if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'Space', 'ShiftLeft', 'ShiftRight', 'KeyE', 'KeyQ', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(e.code)) {
    fly = null;   // 用户开始操作就取消自动过渡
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
    fly = null;
    yaw += (ev.movementX || 0) * 0.0022;
    pitch = Math.max(-1.45, Math.min(1.45, pitch - (ev.movementY || 0) * 0.0022));
  } else if (dragging) {
    fly = null;
    yaw += (ev.clientX - lastMouse.x) * 0.004;
    pitch = Math.max(-1.45, Math.min(1.45, pitch - (ev.clientY - lastMouse.y) * 0.004));
    lastMouse = { x: ev.clientX, y: ev.clientY };
  }
}
function onGlUp() { dragging = false; }

function onWheel3d(ev: WheelEvent) {
  speedMul.value = Math.max(0.25, Math.min(8, speedMul.value * (ev.deltaY < 0 ? 1.15 : 0.87)));
}

function updateCamera(dt: number, now: number) {
  if (stepFly(now)) return;
  const span = result.value?.span || meshSpan || 1024;
  const speed = (span / 14) * speedMul.value;
  let f = 0, rgt = 0, up = 0;
  if (keys.has('KeyW') || keys.has('ArrowUp')) f += 1;
  if (keys.has('KeyS') || keys.has('ArrowDown')) f -= 1;
  if (keys.has('KeyD') || keys.has('ArrowRight')) rgt += 1;
  if (keys.has('KeyA') || keys.has('ArrowLeft')) rgt -= 1;
  if (keys.has('Space') || keys.has('KeyE')) up += 1;
  if (keys.has('ShiftLeft') || keys.has('ShiftRight') || keys.has('KeyQ')) up -= 1;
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
  // 天空 / 雾颜色按维度区分：主世界白天蓝，下界暗红，末地暗紫（否则下界的山会飘在蓝天里）
  const sky: [number, number, number] = meshDim === -1 ? [0.11, 0.045, 0.045] : meshDim === 1 ? [0.055, 0.04, 0.11] : [0.69, 0.80, 0.92];
  gl.clearColor(sky[0], sky[1], sky[2], 1);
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
  gl.uniform3f(gl.getUniformLocation(prog, 'uFog'), sky[0], sky[1], sky[2]);
  gl.uniform1f(gl.getUniformLocation(prog, 'uSpan'), span);
  gl.uniform1f(gl.getUniformLocation(prog, 'uCell'), meshCell);
  gl.uniform2f(gl.getUniformLocation(prog, 'uGrid'), SM_COLS, smRows);
  if (smGlTex) { gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, smGlTex); gl.uniform1i(gl.getUniformLocation(prog, 'uTex'), 0); }
  gl.uniform1f(gl.getUniformLocation(prog, 'uUseTex'), meshOverworld && smGlTex && smAtlas ? 1 : 0);
  gl.bindVertexArray(vao);
  gl.drawElements(gl.TRIANGLES, meshIndexCount, gl.UNSIGNED_INT, 0);
  gl.bindVertexArray(null);
}

let hudTick = 0;
function frame(t: number) {
  raf = requestAnimationFrame(frame);
  const dt = lastT ? Math.min(0.05, (t - lastT) / 1000) : 0;
  lastT = t;
  updateCamera(dt, t);
  drawGl();
  if (++hudTick % 6 === 0) updateCamHud();
}

function onVersionChange() { render(); }

let mounted = false;
onMounted(async () => {
  window.addEventListener('mousemove', onGlMove);
  window.addEventListener('mouseup', onGlUp);
  window.addEventListener('keydown', onMapKey);
  // 用客户端官方方块贴图当结构图标（异步，不阻塞地图渲染）
  invoke<any>('seedmap.structureIcons', { instance: state.info?.selectedInstance || '' }, 30000).then((res) => { if (res?.ok) structureIcons.value = res.icons || {}; }).catch(() => {});
  window.addEventListener('resize', layoutMapSquare);
  if (typeof ResizeObserver !== 'undefined' && stage.value) { mapResizeObs = new ResizeObserver(() => layoutMapSquare()); mapResizeObs.observe(stage.value); }
  nextTick(layoutMapSquare);
  try {
    meta.value = await invoke('seedmap.meta');
    if (!meta.value.available) { renderError.value = 'cubiomes.dll 不可用：' + (meta.value.error || '未找到原生库'); return; }
    let instVersion = state.info?.instances?.instances?.find((i: any) => i.name === state.info?.selectedInstance)?.versionId || '';
    try {
      if (state.info?.selectedInstance) {
        const d = await invoke<any>('instances.detail', { name: state.info.selectedInstance });
        // 以实例详情里的版本为准（比依赖嵌套的 info.instances 更稳）
        if (d?.versionId) instVersion = d.versionId;
        if (d.worlds?.length) seed.value = String(d.worlds[0].seed);
      }
    } catch { /* ignore */ }
    const vs = meta.value.versions || [];
    let match = pickVersion(vs, instVersion);
    if (!instVersion && vs.length) match = vs[vs.length - 1];   // 还没选实例时默认最新版（26.4），不要退回 b1.7
    mc.value = match?.mc ?? vs[0]?.mc ?? 0;
    if (instVersion && match && match.name !== instVersion) {
      versionNote.value = `cubiomes 数据最高支持 ${match.name}，已按最接近的 ${match.name} 生成（实例为 ${instVersion}）`;
    }
    scale.value = 16;
    mounted = true;
    selectDefault();
  } catch (e: any) { renderError.value = e.message; }
});
onUnmounted(() => {
  mounted = false;
  stopLoop();
  window.removeEventListener('mousemove', onGlMove);
  window.removeEventListener('mouseup', onGlUp);
  window.removeEventListener('keydown', onMapKey);
  window.removeEventListener('resize', layoutMapSquare);
  window.removeEventListener('mousemove', onRegionMove);
  window.removeEventListener('mouseup', onRegionUp);
  mapResizeObs?.disconnect(); mapResizeObs = null;
  window.clearTimeout(wheelTimer);
  fly = null;
  // 主动释放 WebGL 上下文：反复进出种子地图不会一直累积上下文直到浏览器强行丢弃
  try { gl?.getExtension('WEBGL_lose_context')?.loseContext(); } catch { /* ignore */ }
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
.map-stage { position: relative; width: 100%; height: calc(100vh - 150px); min-height: 380px; max-height: none; aspect-ratio: auto; display: flex; align-items: center; justify-content: center; border-radius: 10px; overflow: hidden; background: var(--surface-2); cursor: crosshair; }
.map-square { position: relative; flex: none; }
.ov-none { display: none; }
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
.gl-hud { position: absolute; top: 10px; right: 10px; padding: 4px 11px; border-radius: 999px; background: rgba(15, 23, 32, 0.58); color: #fff; pointer-events: none; backdrop-filter: blur(4px); line-height: 1.5; }
.gl-hud b { font-weight: 700; color: #ffe08a; }
.side { position: absolute; right: 8px; top: 44px; bottom: 38px; width: 276px; display: none; flex-direction: column; gap: 10px; overflow-y: auto; z-index: 30; }
.side.open { display: flex; }
.side-card { padding: 14px; }
.struct-list { display: flex; flex-direction: column; gap: 2px; max-height: 300px; overflow-y: auto; }
.struct-row { display: flex; align-items: center; gap: 8px; padding: 4px 6px; border-radius: 8px; cursor: pointer; font-size: 12.5px; }
.struct-row:hover { background: var(--surface-2); }
.hit-list { display: flex; flex-direction: column; gap: 4px; margin-top: 8px; }
.hit-row { display: flex; align-items: center; gap: 7px; font-size: 12px; }
@media (max-width: 1100px) { .map-wrap { flex-direction: column; } .side { width: 100%; flex-direction: row; flex-wrap: wrap; } .side-card { flex: 1; min-width: 240px; } }

/* ================= 5.2 新布局：紧凑操作区 + 几乎全屏地图 ================= */
.page.seedmap { padding: 12px 14px 10px; overflow: hidden; display: flex; flex-direction: column; }
.sm-bar { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; padding: 7px 10px; flex: none; }
.sm-brand { display: inline-flex; align-items: center; gap: 6px; font-size: 13px; font-weight: 700; white-space: nowrap; margin-right: 2px; }
.sm-bar .sm { height: 28px; font-size: 12px; padding: 0 8px; }
.sm-bar .btn.sm { height: 28px; padding: 0 9px; font-size: 12px; }
.sm-bar .check { display: inline-flex; align-items: center; gap: 4px; white-space: nowrap; }
.dim-tabs.sm { display: inline-flex; gap: 2px; background: var(--surface-3); border-radius: 9px; padding: 2px; }
.dim-tabs.sm .dim-tab { height: 24px; padding: 0 8px; border: none; border-radius: 7px; background: transparent; color: var(--text-2); font-size: 11.5px; cursor: pointer; display: inline-flex; align-items: center; gap: 3px; }
.dim-tabs.sm .dim-tab.on { background: var(--surface); color: var(--accent-text); font-weight: 600; box-shadow: var(--shadow-1); }
.map-wrap { position: relative; display: block; margin-top: 8px; flex: 1; min-height: 0; }
.map-wrap .map-card { padding: 8px 10px; }
.map-foot { display: flex; gap: 10px; padding: 6px 4px 0; }
.kbd { display: inline-block; padding: 0 5px; border-radius: 4px; background: var(--surface-3); border: 1px solid var(--border); font-family: var(--mono); font-size: 10.5px; line-height: 1.5; color: var(--text); }
.pick-pin { position: absolute; transform: translate(-50%, -50%); z-index: 6; pointer-events: none; }
.pick-dot { display: block; width: 14px; height: 14px; border-radius: 50%; background: #f59e0b; border: 2px solid #fff; box-shadow: 0 0 0 2px #f59e0b, 0 2px 6px rgba(0,0,0,.35); margin: 0 auto; }
.pick-tag { position: absolute; left: 50%; top: -8px; transform: translate(-50%, -100%); white-space: nowrap; padding: 2px 7px; border-radius: 6px; background: rgba(17,24,39,.9); color: #ffe08a; font-size: 11px; font-weight: 600; }
.region-rect { position: absolute; z-index: 4; pointer-events: none; border: 2px dashed var(--accent); background: color-mix(in srgb, var(--accent) 16%, transparent); border-radius: 4px; box-shadow: 0 0 0 1px rgba(255,255,255,.4) inset; }
.analysis { position: absolute; left: 14px; bottom: 40px; width: 390px; max-width: calc(100% - 28px); max-height: 58%; overflow-y: auto; padding: 12px 14px; z-index: 25; box-shadow: var(--shadow-3); background: var(--surface); }
.ana-scale { padding: 8px 10px; border-radius: 10px; background: var(--surface-2); border: 1px solid var(--border); }
.ana-big { font-size: 19px; font-weight: 700; color: var(--text); }
.ana-structs { display: flex; flex-direction: column; gap: 3px; margin-top: 6px; max-height: 150px; overflow-y: auto; }
.side-card { box-shadow: var(--shadow-2); }
@media (max-width: 1050px) { .hide-narrow { display: none; } .side { top: 44px; bottom: 36px; width: 250px; } }</style>
