<template>
  <div class="page seedmap">
    <div class="head">
      <div>
        <div class="page-title">种子地图</div>
        <div class="page-sub">按游戏真实算法（cubiomes）生成群系与结构位置，和进游戏后一致</div>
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
        <div class="map-stage" ref="stage" @click="onMapClick">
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
        <div v-if="versionNote" class="tiny muted" style="padding: 6px 4px 0; color: var(--warn)">{{ versionNote }}</div>
        <div class="map-foot tiny muted">
          <span>范围 {{ result?.span || '—' }} × {{ result?.span || '—' }} 方块 · 左上角 ({{ result?.left ?? '—' }}, {{ result?.top ?? '—' }})</span>
          <span class="grow"></span>
          <span>点击地图可把该处设为视图中心</span>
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
import { computed, onMounted, ref } from 'vue';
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
  if (rendering.value) return;
  rendering.value = true; renderError.value = '';
  try {
    const res = await invoke<any>('seedmap.render', {
      mc: mc.value, seed: String(seed.value || '0'), dim: dim.value, scale: scale.value,
      cells: 256, centerX: Number(centerX.value) || 0, centerZ: Number(centerZ.value) || 0,
      largeBiomes: largeBiomes.value, showStructures: showStructures.value,
      types: visibleTypes.value,
    });
    if (!res.ok) { renderError.value = res.error || '生成失败'; img.value = ''; result.value = null; }
    else { img.value = res.dataUrl; result.value = res; centerX.value = res.left + Math.floor(res.span / 2); centerZ.value = res.top + Math.floor(res.span / 2); }
  } catch (e: any) { renderError.value = e.message; }
  finally { rendering.value = false; }
}

async function centerAtSpawn() {
  const sp = result.value?.spawn;
  if (sp) { centerX.value = sp.x; centerZ.value = sp.z; render(); }
  else toast('当前维度没有出生点（只有主世界有）', 'info');
}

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

function onVersionChange() { /* mc 变了直接重画 */ render(); }

onMounted(async () => {
  try {
    meta.value = await invoke('seedmap.meta');
    if (!meta.value.available) { renderError.value = 'cubiomes.dll 不可用：' + (meta.value.error || '未找到原生库'); return; }
    // 默认选和当前实例一致的版本
    const instVersion = state.info?.instances?.instances?.find((i: any) => i.name === state.info?.selectedInstance)?.versionId || '';
    const vs = meta.value.versions || [];
    const match = pickVersion(vs, instVersion);
    mc.value = match?.mc ?? vs[0]?.mc ?? 0;
    if (instVersion && match && match.name !== instVersion) {
      versionNote.value = `cubiomes 数据最高支持 ${match.name}，已按最接近的 ${match.name} 生成（实例为 ${instVersion}）`;
    }
    // 默认种子：当前实例第一个存档的种子
    try {
      if (state.info?.selectedInstance) {
        const d = await invoke<any>('instances.detail', { name: state.info.selectedInstance });
        if (d.worlds?.length) seed.value = String(d.worlds[0].seed);
      }
    } catch { /* ignore */ }
    scale.value = 16;
    selectDefault();
  } catch (e: any) { renderError.value = e.message; }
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
.side { width: 268px; flex: none; display: flex; flex-direction: column; gap: 12px; max-height: calc(100vh - 220px); overflow-y: auto; }
.side-card { padding: 14px; }
.struct-list { display: flex; flex-direction: column; gap: 2px; max-height: 300px; overflow-y: auto; }
.struct-row { display: flex; align-items: center; gap: 8px; padding: 4px 6px; border-radius: 8px; cursor: pointer; font-size: 12.5px; }
.struct-row:hover { background: var(--surface-2); }
.hit-list { display: flex; flex-direction: column; gap: 4px; margin-top: 8px; }
.hit-row { display: flex; align-items: center; gap: 7px; font-size: 12px; }
@media (max-width: 1100px) { .map-wrap { flex-direction: column; } .side { width: 100%; flex-direction: row; flex-wrap: wrap; } .side-card { flex: 1; min-width: 240px; } }
</style>
