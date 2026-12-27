<template>
  <div class="page projection">
    <div class="head">
      <div>
        <div class="page-title">投影 · 蓝图库</div>
        <div class="page-sub">打开 .litematic / .schem / .nbt / .schematic 做 3D 预览（WASD 漫游）；蓝图列表来自 MCS 蓝图站（mcschematic.top）</div>
      </div>
      <div class="row" style="gap: 8px">
        <button class="btn primary" :disabled="projLoading" @click="pickFile">
          <Icon name="folder" :size="14" /> {{ projLoading ? '正在解析…' : '打开投影文件…' }}
        </button>
        <button class="btn" @click="loadDemo"><Icon name="cube" :size="14" /> 加载示例</button>
        <button class="btn" @click="openSite"><Icon name="external" :size="14" /> 打开蓝图站</button>
      </div>
    </div>

    <!-- ============ 3D 投影预览（旧界面 ProjectionView3D 的 WebView 版） ============ -->
    <div class="viewer-grid">
      <div class="card viewer-card">
        <div class="viewer-head">
          <template v-if="proj">
            <div class="proj-name ellipsis"><Icon name="cube" :size="16" /> {{ proj.name }}</div>
            <span class="chip accent">{{ proj.formatName }}</span>
            <span class="chip">{{ proj.sizeX }} × {{ proj.sizeY }} × {{ proj.sizeZ }}</span>
            <span class="chip">{{ proj.nonAir }} 个方块</span>
            <span v-if="proj.entityCount" class="chip" :title="'投影里有 ' + proj.entityCount + ' 个实体：3D 里用彩色标记盒标出位置（不绘制生物模型）'">实体 {{ proj.entityCount }}</span>
            <span v-if="texLoaded" class="chip ok" :title="texNote">官方材质 {{ texLoaded }} 种 · 缺 {{ texMissing }}</span>
            <span v-if="proj.author" class="tiny muted">by {{ proj.author }}</span>
            <div class="grow"></div>
            <span class="tiny muted num" v-if="triangles">{{ triangles.toLocaleString() }} 个面</span>
          </template>
          <template v-else>
            <div class="proj-name muted"><Icon name="cube" :size="16" /> 还没有打开投影</div>
            <div class="grow"></div>
            <span class="tiny muted">也可以从下方选一个实例里的投影文件</span>
          </template>
        </div>

        <div v-if="projError" class="proj-error tiny"><Icon name="alert" :size="14" /> {{ projError }}</div>

        <div class="viewer-stage" ref="glwrap" v-show="proj">
          <canvas ref="glcanvas" class="gl-canvas" tabindex="0" @mousedown="onDown"></canvas>
          <div v-if="meshBuilding" class="stage-msg"><Icon name="refresh" :size="14" class="spin" /> 正在生成网格…</div>
          <div v-else-if="!pointerLocked" class="gl-hint"><Icon name="mouse-pointer" :size="13" /> 点击画面开始 WASD 漫游 · 空格 / E 上升 · Shift / Q 下降 · R 重置视角</div>
          <div v-if="pointerLocked" class="gl-hint locked"><Icon name="check" :size="13" /> 鼠标已锁定 · Esc 释放 · 空格 / E 上升 · Shift / Q 下降 · R 重置视角</div>
        </div>

        <div v-if="!proj" class="viewer-empty">
          <div class="empty-icon"><Icon name="cube" :size="22" /></div>
          <div class="empty-title">3D 投影预览</div>
          <div class="tiny muted">支持 .litematic / .schem / .nbt / .schematic。打开后可用 WASD 飞行、空格 / Shift 升降、鼠标转视角。<br />旧界面的投影功能（分层、选块替换、另存为、格式升级）仍可在「更多 → 旧版完整界面」里使用。</div>
        </div>

        <div v-if="proj" class="viewer-bar">
          <span class="tiny muted">Y 层范围</span>
          <input type="number" class="input num" style="width: 64px; height: 28px" :min="0" :max="proj.sizeY - 1" v-model.number="sliceFrom" />
          <span class="tiny muted">~</span>
          <input type="number" class="input num" style="width: 64px; height: 28px" :min="0" :max="proj.sizeY - 1" v-model.number="sliceTo" />
          <button class="btn sm" @click="buildFromSlice">应用分层</button>
          <button class="btn sm ghost" @click="resetSlice">全部层</button>
          <span class="grow"></span>
          <span class="tiny muted num">移动速度 ×{{ speedMul.toFixed(1) }}（滚轮调节）</span>
        </div>
      </div>

      <aside class="side">
        <div class="card side-card" v-if="proj && entityKinds.length">
          <div class="section-title"><Icon name="users" :size="15" /> 投影实体 · {{ proj.entityCount }}</div>
          <div class="mat-list">
            <div v-for="e in entityKinds" :key="e.id" class="mat-row">
              <span class="mat-color" :style="{ background: argb(e.color) }"></span>
              <span class="grow ellipsis" :title="e.id">{{ shortName(e.id) }}</span>
              <span class="tiny muted num">{{ e.count.toLocaleString() }}</span>
            </div>
          </div>
          <div class="tiny muted" style="margin-top: 6px">标记盒颜色：金＝展示类（物品展示框 / 画 / 掉落物 / 船 / 矿车），蓝＝盔甲架与玩家，绿＝友好生物，紫＝水生 / 史莱姆，红＝其它生物。</div>
        </div>

        <div class="card side-card" v-if="proj">
          <div class="section-title"><Icon name="package" :size="15" /> 主要材料</div>
          <div class="mat-list">
            <div v-for="m in proj.counts" :key="m.name" class="mat-row">
              <span class="mat-color" :style="{ background: argb(m.color) }"></span>
              <span class="grow ellipsis" :title="m.name">{{ shortName(m.name) }}</span>
              <span class="tiny muted num">{{ m.count.toLocaleString() }}</span>
            </div>
          </div>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="folder" :size="15" /> 实例里的投影文件</div>
          <div class="row" style="margin: 8px 0; gap: 6px">
            <select v-model="filesInstance" class="select grow" style="height: 30px; font-size: 12px" @change="loadFiles">
              <option value="">当前实例</option>
              <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }}</option>
            </select>
            <button class="btn sm" @click="loadFiles"><Icon name="refresh" :size="13" /></button>
          </div>
          <div class="file-list" v-if="files.length">
            <button v-for="f in files" :key="f.path" class="file-row" :title="f.path" @click="loadPath(f.path)">
              <Icon name="cube" :size="14" />
              <span class="grow ellipsis">{{ f.file }}</span>
              <span class="tiny muted num">{{ fmtBytes(f.size) }}</span>
            </button>
          </div>
          <div v-else class="tiny muted">这个实例的 schematics 目录里还没有投影文件。</div>
          <div class="tiny muted" style="margin-top: 6px">找不到就在游戏里把 .schem 放进 schematics 目录，或用上面的「打开投影文件…」。</div>
        </div>
      </aside>
    </div>

    <!-- ============ 蓝图库 ============ -->
    <div class="section-title lib-title"><Icon name="cube" :size="16" /> 投影蓝图库</div>
    <div class="card toolbar">
      <div class="row">
        <span class="tiny muted">按实例筛选</span>
        <select v-model="instanceName" class="select" style="width: 210px">
          <option value="">全部（不按版本过滤）</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
        </select>
      </div>
      <div class="grow"></div>
      <span v-if="targetInstance" class="chip accent">
        只显示 ≤ {{ targetInstance.versionId }} 的投影
      </span>
      <span v-else class="tiny muted">不显示高于实例版本的投影（低版本打不开高版本投影）</span>
    </div>

    <div v-if="error" class="card pad" style="margin-top: 10px; border-color: var(--danger); color: var(--danger)">{{ error }}</div>

    <div v-if="loading && !items.length" class="grid" style="margin-top: 12px">
      <div v-for="i in 6" :key="i" class="skeleton" style="height: 210px; border-radius: 14px"></div>
    </div>

    <div v-else-if="items.length" class="grid" style="margin-top: 12px">
      <div v-for="b in items" :key="b.id" class="card bp">
        <div class="bp-cover">
          <img v-if="b.icon" :src="b.icon" loading="lazy" alt="" @error="b.icon = ''" />
          <Icon v-else name="cube" :size="34" />
        </div>
        <div class="bp-body">
          <div class="bp-title ellipsis" :title="b.title">{{ b.title }}</div>
          <div class="tiny muted ellipsis">{{ b.author || '未知作者' }}</div>
          <div class="row" style="gap: 6px; margin-top: 6px; flex-wrap: wrap">
            <span v-if="b.gameVersion" class="chip" :class="fits(b.gameVersion) ? 'ok' : 'warn'">{{ b.gameVersion }}</span>
            <span v-if="b.downloads" class="tiny muted num">{{ fmtCount(b.downloads) }} 下载</span>
          </div>
          <div class="bp-desc clamp2">{{ b.desc }}</div>
          <div class="bp-actions">
            <button class="btn sm primary" @click="open(b)"><Icon name="external" :size="13" /> 打开蓝图页</button>
            <button class="btn sm ghost" @click="copy(b.pageUrl)" title="复制链接"><Icon name="copy" :size="13" /></button>
          </div>
        </div>
      </div>
    </div>

    <div v-else-if="!loading" class="empty card" style="margin-top: 12px">
      <div class="empty-icon"><Icon name="cube" :size="20" /></div>
      <div class="empty-title">没有符合条件的投影</div>
      <div class="tiny">{{ targetInstance ? '当前实例版本下没有可用的投影；换一个实例或打开蓝图站浏览。' : '蓝图站暂时没有返回内容。' }}</div>
      <button class="btn sm" @click="openSite"><Icon name="external" :size="13" /> 去蓝图站看看</button>
    </div>

    <div v-if="totalPages > 1" class="pager">
      <button class="btn sm" :disabled="page <= 1 || loading" @click="go(page - 1)"><Icon name="chevron-left" :size="14" /> 上一页</button>
      <span class="tiny muted">第 {{ page }} / {{ totalPages }} 页 · 共 {{ total }} 个蓝图</span>
      <button class="btn sm" :disabled="page >= totalPages || loading" @click="go(page + 1)">下一页 <Icon name="chevron-right" :size="14" /></button>
    </div>

    <div class="note card">
      <div class="section-title"><Icon name="info" :size="15" /> 说明</div>
      <ul class="tiny muted note-list">
        <li>投影列表直接来自 <b>MCS 蓝图站</b> 的公开接口，不再走 CurseForge。</li>
        <li>选定实例后，<b>高于实例版本的投影会被隐藏</b>：低版本游戏打不开高版本的结构文件。</li>
        <li>3D 预览优先使用官方方块贴图（取不到时用代表色）；<b>不透明方块先画，半透明液体 / 玻璃 / 冰后画并按到镜头的距离从远到近逐帧重排</b>，避免水中远近视差错乱。</li>
        <li>投影里的<b>实体用彩色标记盒</b>标出位置与种类（不绘制生物模型；方块实体如箱子 / 告示牌只画方块本身）。标记盒不参与贴图，按类别着色。</li>
        <li><b>WASD</b> 移动、<b>空格 / E</b> 上升、<b>Shift / Q</b> 下降、<b>R</b> 重置视角、点击画面后移动鼠标转视角、滚轮调速、Esc 释放鼠标。</li>
      </ul>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast, fmtBytes } from '../store';

// ---------------- 蓝图列表（原有） ----------------
const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const items = ref<any[]>([]);
const loading = ref(true);
const error = ref('');
const page = ref(1);
const totalPages = ref(1);
const total = ref(0);

const targetInstance = computed(() => instances.value.find((i: any) => i.name === instanceName.value));

function fits(v: string | null) {
  const inst = targetInstance.value?.versionId;
  if (!v || !inst) return true;
  const a = v.replace(/^v/i, '').split(/[-+ ]/)[0].split('.').map((x) => parseInt(x) || 0);
  const b = inst.replace(/^v/i, '').split(/[-+ ]/)[0].split('.').map((x) => parseInt(x) || 0);
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const x = a[i] || 0, y = b[i] || 0;
    if (x !== y) return x < y;
  }
  return true;
}

async function load(p = 1) {
  loading.value = true; error.value = '';
  page.value = p;
  try {
    const res = await invoke<any>('download.search', {
      source: 'blueprint', kind: 'schematic', instance: instanceName.value || '',
      offset: (p - 1) * 24, limit: 24,
    });
    if (res.error) error.value = '蓝图站返回错误：' + res.error;
    items.value = res.items || [];
    total.value = res.total || 0;
    totalPages.value = res.totalPages || 1;
  } catch (e: any) { error.value = e.message; items.value = []; }
  finally { loading.value = false; }
}

function go(p: number) { load(p); }
function open(b: any) { invoke('app.openUrl', { url: b.pageUrl }).catch(() => {}); }
function openSite() { invoke('app.openUrl', { url: 'https://www.mcschematic.top/topics/litematica-blueprints' }).catch(() => {}); }
function fmtCount(n: number) {
  if (!n) return '0';
  if (n >= 1e8) return (n / 1e8).toFixed(1) + ' 亿';
  if (n >= 1e4) return (n / 1e4).toFixed(1) + ' 万';
  return String(n);
}
async function copy(t: string) {
  try { await navigator.clipboard.writeText(t); toast('已复制链接', 'ok'); } catch { toast('复制失败', 'warn'); }
}

watch(instanceName, () => { load(1); loadFiles(); });

// ---------------- 3D 投影预览 ----------------
const proj = ref<any>(null);
const projError = ref('');
const projLoading = ref(false);
const files = ref<any[]>([]);
const filesInstance = ref('');
const sliceFrom = ref(0);
const sliceTo = ref(0);
const speedMul = ref(1);
const meshBuilding = ref(false);
const triangles = ref(0);
const glwrap = ref<HTMLElement | null>(null);
const glcanvas = ref<HTMLCanvasElement | null>(null);
const pointerLocked = ref(false);

let gl: WebGL2RenderingContext | null = null;
let prog: WebGLProgram | null = null;
let vao: WebGLVertexArrayObject | null = null;
let alphaBuf: WebGLBuffer | null = null;
let posBuf: WebGLBuffer | null = null, colBuf: WebGLBuffer | null = null, nrmBuf: WebGLBuffer | null = null, idxBuf: WebGLBuffer | null = null, uvBuf: WebGLBuffer | null = null;
// 方块贴图图集（每块 3 个面：侧面 / 顶面 / 底面）
const ATLAS_COLS = 16, TILE = 32;
let texAtlas: HTMLCanvasElement | null = null, glTexVal: WebGLTexture | null = null, texRows = 1;
let texTint: number[] = [];
const texLoaded = ref(0), texMissing = ref(0), texNote = ref("");
let indexCount = 0;
// —— 半透明排序（水 / 玻璃 / 冰…）：不透明四边形在前、半透明在后；半透明每帧按到镜头距离降序重排索引 ——
let opaqueIndexCount = 0;
let transQuadCount = 0;
let transCentroids = new Float32Array(0);   // 每个半透明四边形质心 (x,y,z)
let transOrder = new Uint32Array(0);
let transDist = new Float32Array(0);
let transIdxScratch = new Uint32Array(0);
let sortCamX = NaN, sortCamY = NaN, sortCamZ = NaN;
let transSorted = false;
// —— 实体标记盒（独立 VAO / 缓冲，绘制时不采样方块贴图）——
let entVao: WebGLVertexArrayObject | null = null;
let entPosBuf: WebGLBuffer | null = null, entColBuf: WebGLBuffer | null = null, entNrmBuf: WebGLBuffer | null = null, entUvBuf: WebGLBuffer | null = null, entAlphaBuf: WebGLBuffer | null = null, entIdxBuf: WebGLBuffer | null = null;
let entityIndexCount = 0;
let entityShown = 0;
const entities = ref<any[]>([]);
let raf = 0, lastT = 0;
let camX = 0, camY = 0, camZ = 0, yaw = 0, pitch = 0;
const keys = new Set<string>();
let dragging = false, lastMouse = { x: 0, y: 0 };
let bound = false, ro: ResizeObserver | null = null;
let blocksCache: Uint16Array | null = null;
let paletteAir: boolean[] = [];
let paletteBoxes: number[][][] = [];
let paletteOpaque: boolean[] = [];
let paletteAlpha: number[] = [];
/** 液体 / 玻璃的近似透明度（0..1）；其余不透明方块 = 1 */
function blockAlpha(name: string): number {
  const { id, props } = parseStateName(name);
  if (id === 'water' || id === 'flowing_water' || id === 'bubble_column') return 0.74;
  if (id === 'lava' || id === 'flowing_lava') return 0.9;
  if (id === 'ice' || id === 'frosted_ice' || id === 'blue_ice') return 0.78;
  if (id === 'slime_block' || id === 'honey_block') return 0.8;
  if (id === 'glass' || id === 'glass_pane' || id === 'tinted_glass' || /_stained_glass(_pane)?$/.test(id)) return 0.6;
  if (id === 'nether_portal' || id === 'end_portal') return 0.55;
  if (props.waterlogged === 'true') return 1; // 仅方块本体走自身贴图；含水不单独绘制
  return 1;
}
let projSizeX = 0, projSizeY = 0, projSizeZ = 0;
let meshSpan = 1;

/** 实体标记盒颜色（按类别）：金＝展示类，蓝＝盔甲架 / 玩家，绿＝友好生物，紫＝水生 / 史莱姆，红＝其它生物。 */
function entityColor(id: string): number {
  const n = String(id || '').replace(/^minecraft:/, '').toLowerCase();
  if (/item_frame|painting|^item$|^arrow$|spectral_arrow|trident|experience_orb|eye_of_ender|firework|boat|minecart|leash_knot|falling_block|tnt|end_crystal/.test(n)) return 0xF0C23A;
  if (/armor_stand|^player$|npc|mannequin/.test(n)) return 0x3FB2F0;
  if (/slime|magma_cube|squid|glow_squid|dolphin|axolotl|tadpole|fish|pufferfish|cod$|salmon|tropical_fish|glow_item|strider/.test(n)) return 0xC56BF0;
  if (/villager|trader|golem|allay|wolf|cat$|ocelot|horse|donkey|mule|llama|camel|parrot|fox|rabbit|bee|panda|turtle|frog|goat|sniffer|sheep|cow|pig|chicken|mooshroom|sheep|polar_bear|strider|bat|snow_golem/.test(n)) return 0x5CD06E;
  return 0xE85A55;
}
const entityKinds = computed(() => {
  const m = new Map<string, number>();
  for (const e of entities.value) { const id = String(e?.id || 'minecraft:unknown'); m.set(id, (m.get(id) || 0) + 1); }
  return [...m.entries()].sort((a, b) => b[1] - a[1]).slice(0, 10).map(([id, count]) => ({ id, count, color: entityColor(id) }));
});

function shortName(n: string) { return n.replace(/^minecraft:/, '').replace(/_/g, ' '); }
function argb(c: number) { const u = c >>> 0; return `rgb(${(u >> 16) & 255},${(u >> 8) & 255},${u & 255})`; }
function isAirName(n: string) { return /(^|:)(air|cave_air|void_air|structure_void)$/.test(n || ''); }

async function loadPendingDrop() {
  const pending = state.pendingProjection;
  if (!pending) return;
  state.pendingProjection = null;
  if (pending.path) { await loadPath(pending.path); return; }
  if (!pending.base64) return;
  projLoading.value = true; projError.value = '';
  try {
    const res = await invoke<any>('projection.loadBytes', { name: pending.name || 'dropped.litematic', base64: pending.base64 }, 120000);
    if (res?.ok) {
      await acceptProjection(res);
      // 字节兜底加载落到缓存目录的文件名带随机前缀：显示时还原成用户拖入的文件名
      if (proj.value && pending.name) proj.value = { ...proj.value, name: pending.name.replace(/\.[^.]+$/, '') };
    }
    else projError.value = res?.error || '打开拖入的投影失败';
  } catch (e: any) { projError.value = e.message; }
  finally { projLoading.value = false; }
}
const onOpenProjection = () => { loadPendingDrop(); };

async function loadPath(path: string) {
  projLoading.value = true; projError.value = '';
  try {
    const res = await invoke<any>('projection.load', { path });
    if (!res?.ok) { projError.value = res?.error || '打开失败'; return; }
    await acceptProjection(res);
  } catch (e: any) { projError.value = e.message; }
  finally { projLoading.value = false; }
}

async function pickFile() {
  projLoading.value = true; projError.value = '';
  try {
    const res = await invoke<any>('projection.pick');
    if (res?.ok) await acceptProjection(res);
    else if (!res?.cancelled) projError.value = res?.error || '打开失败';
  } catch (e: any) { projError.value = e.message; }
  finally { projLoading.value = false; }
}

async function loadDemo() {
  projLoading.value = true; projError.value = '';
  try {
    const res = await invoke<any>('projection.load', { demo: true });
    if (res?.ok) await acceptProjection(res);
    else projError.value = res?.error || '示例文件缺失（Assets/demo/house.schem）';
  } catch (e: any) { projError.value = e.message; }
  finally { projLoading.value = false; }
}

async function acceptProjection(res: any) {
  proj.value = res;
  sliceFrom.value = 0; sliceTo.value = Math.max(0, (res.sizeY || 1) - 1);
  projSizeX = res.sizeX; projSizeY = res.sizeY; projSizeZ = res.sizeZ;
  paletteAir = (res.palette || []).map((n: string) => isAirName(n));
  paletteBoxes = (res.palette || []).map((n: string) => blockBoxes(n));
  paletteOpaque = (res.palette || []).map((n: string) => isOpaqueName(n));
  paletteAlpha = (res.palette || []).map((n: string) => blockAlpha(n));
  entities.value = Array.isArray(res.entities) ? res.entities : [];
  // gzip 解压方块数组（ushort 小端）
  const bin = atob(res.blocks || '');
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  let raw: ArrayBuffer;
  try {
    const ds = new (window as any).DecompressionStream('gzip');
    raw = await new Response(new Blob([bytes]).stream().pipeThrough(ds)).arrayBuffer();
  } catch (e: any) { projError.value = '无法解压方块数据：' + e.message; return; }
  blocksCache = new Uint16Array(raw);
  await loadTextures();
  await nextTick();
  ensureGl();
  if (gl && texAtlas) ensureTexture();
  buildMesh();
  fitCamera();
  startLoop();
}

function buildFromSlice() {
  if (!proj.value) return;
  sliceFrom.value = Math.max(0, Math.min(projSizeY - 1, Math.round(sliceFrom.value) || 0));
  sliceTo.value = Math.max(sliceFrom.value, Math.min(projSizeY - 1, Math.round(sliceTo.value) || 0));
  buildMesh();
}
function resetSlice() {
  sliceFrom.value = 0; sliceTo.value = Math.max(0, projSizeY - 1);
  buildMesh();
}

function ensureGl() {
  if (gl) return;
  const cv = glcanvas.value; if (!cv) return;
  try {
    const ctx = cv.getContext('webgl2', { antialias: true, alpha: false });
    if (!ctx) { projError.value = '当前环境不支持 WebGL2，3D 预览不可用'; return; }
    gl = ctx;
    const vs = `#version 300 es
      in vec3 aPos; in vec3 aCol; in vec3 aNrm; in vec2 aUV; in float aAlpha;
      uniform mat4 uProj; uniform mat4 uView;
      out vec3 vCol; out vec3 vNrm; out vec3 vPos; out vec2 vUv; out float vAlpha;
      void main() { gl_Position = uProj * uView * vec4(aPos, 1.0); vCol = aCol; vNrm = aNrm; vPos = aPos; vUv = aUV; vAlpha = aAlpha; }`;
    const fs = `#version 300 es
      precision highp float;
      in vec3 vCol; in vec3 vNrm; in vec3 vPos; in vec2 vUv; in float vAlpha;
      uniform vec3 uCam; uniform float uSpan; uniform sampler2D uTex; uniform float uUseTex;
      out vec4 outColor;
      void main() {
        vec3 base;
        if (uUseTex > 0.5) {
          vec4 tx = texture(uTex, vUv);
          if (tx.a < 0.12) discard;
          base = tx.rgb * vCol;
        } else { base = vCol; }
        float dist = length(vPos - uCam);
        float fog = clamp((dist - uSpan * 1.1) / (uSpan * 2.6), 0.0, 1.0);
        vec3 c = mix(base, vec3(0.80, 0.86, 0.93), fog * 0.65);
        outColor = vec4(c, vAlpha);
      }`;
    const compile = (type: number, src: string) => {
      const s = ctx.createShader(type)!; ctx.shaderSource(s, src); ctx.compileShader(s);
      if (!ctx.getShaderParameter(s, ctx.COMPILE_STATUS)) throw new Error(ctx.getShaderInfoLog(s) || 'shader error');
      return s;
    };
    const p = ctx.createProgram()!;
    ctx.attachShader(p, compile(ctx.VERTEX_SHADER, vs));
    ctx.attachShader(p, compile(ctx.FRAGMENT_SHADER, fs));
    ctx.bindAttribLocation(p, 0, 'aPos'); ctx.bindAttribLocation(p, 1, 'aCol'); ctx.bindAttribLocation(p, 2, 'aNrm'); ctx.bindAttribLocation(p, 3, 'aUV'); ctx.bindAttribLocation(p, 4, 'aAlpha');
    ctx.linkProgram(p);
    if (!ctx.getProgramParameter(p, ctx.LINK_STATUS)) throw new Error(ctx.getProgramInfoLog(p) || 'link error');
    prog = p;
    vao = ctx.createVertexArray();
    posBuf = ctx.createBuffer(); colBuf = ctx.createBuffer(); nrmBuf = ctx.createBuffer(); idxBuf = ctx.createBuffer(); uvBuf = ctx.createBuffer(); alphaBuf = ctx.createBuffer();
    ctx.bindVertexArray(vao);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, posBuf); ctx.enableVertexAttribArray(0); ctx.vertexAttribPointer(0, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, colBuf); ctx.enableVertexAttribArray(1); ctx.vertexAttribPointer(1, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, nrmBuf); ctx.enableVertexAttribArray(2); ctx.vertexAttribPointer(2, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, uvBuf); ctx.enableVertexAttribArray(3); ctx.vertexAttribPointer(3, 2, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, alphaBuf); ctx.enableVertexAttribArray(4); ctx.vertexAttribPointer(4, 1, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, idxBuf);
    ctx.bindVertexArray(null);
    ctx.enable(ctx.DEPTH_TEST);
    ctx.disable(ctx.CULL_FACE);
    ctx.enable(ctx.BLEND); ctx.blendFunc(ctx.SRC_ALPHA, ctx.ONE_MINUS_SRC_ALPHA);
    resizeGl();
    if (glwrap.value && typeof ResizeObserver !== 'undefined') {
      ro = new ResizeObserver(() => resizeGl()); ro.observe(glwrap.value);
    }
  } catch (e: any) { projError.value = e.message || String(e); gl = null; }
}

function resizeGl() {
  const cv = glcanvas.value; if (!cv || !gl || !glwrap.value) return;
  const r = glwrap.value.getBoundingClientRect();
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const w = Math.max(1, Math.round(r.width * dpr)), h = Math.max(1, Math.round(r.height * dpr));
  if (cv.width !== w || cv.height !== h) { cv.width = w; cv.height = h; }
}

const FACES: [number, number, number, number[][]][] = [
  // [法线 x,y,z], 4 角点偏移（以方块为单位）
  [0, 1, 0, [[0, 1, 0], [0, 1, 1], [1, 1, 1], [1, 1, 0]]],
  [0, -1, 0, [[0, 0, 0], [1, 0, 0], [1, 0, 1], [0, 0, 1]]],
  [1, 0, 0, [[1, 0, 0], [1, 1, 0], [1, 1, 1], [1, 0, 1]]],
  [-1, 0, 0, [[0, 0, 0], [0, 0, 1], [0, 1, 1], [0, 1, 0]]],
  [0, 0, 1, [[0, 0, 1], [1, 0, 1], [1, 1, 1], [0, 1, 1]]],
  [0, 0, -1, [[0, 0, 0], [0, 1, 0], [1, 1, 0], [1, 0, 0]]],
];

// ===== 不完整方块 / 流体的近似几何（投影预览用；实体用上面的标记盒表示，不绘制生物模型）=====
const CUBE_BOX: number[][] = [[0, 0, 0, 1, 1, 1]];
function parseStateName(name: string): { id: string; props: Record<string, string> } {
  const s = String(name || '').replace(/^minecraft:/, '');
  const i = s.indexOf('[');
  if (i < 0) return { id: s, props: {} };
  const props: Record<string, string> = {};
  const body = s.slice(i + 1).replace(/\]\s*$/, '');
  for (const kv of body.split(',')) { const eq = kv.indexOf('='); if (eq > 0) props[kv.slice(0, eq).trim()] = kv.slice(eq + 1).trim(); }
  return { id: s.slice(0, i), props };
}
function isOpaqueName(name: string): boolean {
  const { id } = parseStateName(name);
  if (/glass|leaves|water|lava|ice$|slime_block|honey_block|pane$|_door$|_trapdoor$|_fence$|_gate$|_wall$|rail$|torch$|flower|sapling|carpet|pressure_plate|button$|sign$|banner$|_bed$|chest$|barrier$|light$|_air$/.test(id)) return false;
  const b = blockBoxes(name);
  return b.length === 1 && b[0].join(',') === '0,0,0,1,1,1';
}
/** 返回该方块在 1×1×1 格内的若干长方体 [x0,y0,z0,x1,y1,z1]（0..1）。 */
function blockBoxes(name: string): number[][] {
  const { id, props } = parseStateName(name);
  if (id === 'air' || id === 'cave_air' || id === 'void_air' || id === 'structure_void' || id === 'light' || id === 'barrier') return [];
  if (/_slab$/.test(id)) {
    const half = props.type === 'double' || props.type === 'full' ? 'full' : (props.type === 'top' || props.half === 'top' ? 'top' : 'bottom');
    if (half === 'full') return CUBE_BOX;
    return [half === 'top' ? [0, 0.5, 0, 1, 1, 1] : [0, 0, 0, 1, 0.5, 1]];
  }
  if (/_stairs$/.test(id)) {
    const top = props.half === 'top';
    const yb = top ? 0.5 : 0, yt = top ? 1 : 0.5, yu0 = top ? 0 : 0.5, yu1 = top ? 0.5 : 1;
    const boxes: number[][] = [[0, yb, 0, 1, yt, 1]];
    const f = props.facing || 'north';
    if (f === 'north') boxes.push([0, yu0, 0, 1, yu1, 0.5]);
    else if (f === 'south') boxes.push([0, yu0, 0.5, 1, yu1, 1]);
    else if (f === 'west') boxes.push([0, yu0, 0, 0.5, yu1, 1]);
    else boxes.push([0.5, yu0, 0, 1, yu1, 1]);
    return boxes;
  }
  if (/_fence$/.test(id)) return [[0.375, 0, 0.375, 0.625, 1, 0.625]];
  if (/_wall$/.test(id)) return [[0.3125, 0, 0.3125, 0.6875, 1, 0.6875]];
  if (/_pane$/.test(id) || id === 'iron_bars') return [[0.4375, 0, 0.4375, 0.5625, 1, 0.5625]];
  if (/_trapdoor$/.test(id)) return props.open === 'true' ? [[0, 0, 0, 1, 1, 0.1875]] : [[0, 0, 0, 1, 0.1875, 1]];
  if (/_carpet$/.test(id)) return [[0, 0, 0, 1, 0.0625, 1]];
  if (id === 'snow') return [[0, 0, 0, 1, Math.min(8, Math.max(1, parseInt(props.layers || '1') || 1)) / 8, 1]];
  if (/_pressure_plate$/.test(id)) return [[0.0625, 0, 0.0625, 0.9375, 0.0625, 0.9375]];
  if (/_door$/.test(id) || /_fence_gate$/.test(id)) return [[0.375, 0, 0, 0.625, 1, 0.1875]];
  if (id === 'water' || id === 'flowing_water' || id === 'bubble_column' || id === 'lava' || id === 'flowing_lava') {
    const lvl = parseInt(props.level || '0') || 0;
    const falling = props.falling === 'true' || lvl >= 8;
    const h = falling ? 1 : (lvl === 0 ? 0.875 : Math.max(0.125, (8 - lvl) / 8));
    // 含水方块（waterlogged）：只画水体积，若本身是空气类会自动用本分支
    return [[0, 0, 0, 1, h, 1]];
  }
  if (id === 'chest' || id === 'ender_chest' || id === 'trapped_chest') return [[0.0625, 0, 0.0625, 0.9375, 0.875, 0.9375]];
  if (id === 'farmland' || id === 'dirt_path') return [[0, 0, 0, 1, 0.9375, 1]];
  if (id === 'enchanting_table' || id === 'end_portal_frame') return [[0, 0, 0, 1, 0.75, 1]];
  if (id === 'cake') return [[0.0625, 0, 0.0625, 0.9375, 0.5, 0.9375]];
  if (/_bed$/.test(id)) return [[0, 0, 0, 1, 0.5625, 1]];
  if (id === 'brewing_stand' || id === 'cauldron' || id === 'hopper' || id === 'anvil' || id === 'chipped_anvil' || id === 'damaged_anvil' || id === 'composter' || id === 'lectern') return [[0.125, 0, 0.125, 0.875, 0.875, 0.875]];
  if (id === 'torch' || id === 'wall_torch' || id === 'soul_torch' || id === 'redstone_torch' || id === 'redstone_wall_torch') return [[0.4375, 0, 0.4375, 0.5625, 0.625, 0.5625]];
  if (/_sapling$/.test(id) || /_tulip$/.test(id) || id === 'dandelion' || id === 'poppy' || id === 'blue_orchid' || id === 'allium' || id === 'oxeye_daisy' || id === 'cornflower' || id === 'lily_of_the_valley' || id === 'short_grass' || id === 'grass' || id === 'fern' || id === 'dead_bush' || id === 'sweet_berry_bush') return [[0.3125, 0, 0.3125, 0.6875, 0.8125, 0.6875]];
  return CUBE_BOX;
}
/** 生成实体标记盒网格（每个实体一个 0.6×0.8×0.6 的彩色小盒，底在实体坐标处），上传到独立 VAO（绘制时不采样方块贴图）。返回四边形数。 */
function buildEntityMesh(y0: number, y1: number, sx: number, sz: number): number {
  const ctx = gl;
  entityIndexCount = 0; entityShown = 0;
  if (!ctx) return 0;
  const list = entities.value.filter((e: any) => {
    const ex = Number(e?.x), ey = Number(e?.y), ez = Number(e?.z);
    if (!isFinite(ex) || !isFinite(ey) || !isFinite(ez)) return false;
    const fy = Math.floor(ey);
    return fy >= y0 && fy <= y1 && ex >= -1 && ez >= -1 && ex <= sx + 1 && ez <= sz + 1;
  }).slice(0, 4000);
  if (!list.length) return 0;
  const quads = list.length * 6;
  const pos = new Float32Array(quads * 4 * 3), col = new Float32Array(quads * 4 * 3), nrm = new Float32Array(quads * 4 * 3);
  const uvs = new Float32Array(quads * 4 * 2), alphas = new Float32Array(quads * 4), idx = new Uint32Array(quads * 6);
  const ox = sx / 2, oz = sz / 2;
  let v = 0, k = 0;
  for (const e of list) {
    const c = entityColor(e.id);
    const cr = ((c >> 16) & 255) / 255, cg = ((c >> 8) & 255) / 255, cb = (c & 255) / 255;
    const x0 = Number(e.x) - 0.3 - ox, yb = Number(e.y) + 0.05, z0 = Number(e.z) - 0.3 - oz;
    const wx = 0.6, hy = 0.8, wz = 0.6;
    for (let f = 0; f < 6; f++) {
      const [nx, ny, nz, corners] = FACES[f];
      const shade = ny === 1 ? 1.0 : ny === -1 ? 0.55 : ny !== 0 ? 0.82 : (nz !== 0 ? 0.7 : 0.86);
      for (let q = 0; q < 4; q++) {
        const co = corners[q];
        pos[v * 3] = x0 + co[0] * wx; pos[v * 3 + 1] = yb + co[1] * hy; pos[v * 3 + 2] = z0 + co[2] * wz;
        col[v * 3] = cr * shade; col[v * 3 + 1] = cg * shade; col[v * 3 + 2] = cb * shade;
        nrm[v * 3] = nx; nrm[v * 3 + 1] = ny; nrm[v * 3 + 2] = nz;
        alphas[v] = 1;
        v++;
      }
      const base = v - 4;
      idx[k++] = base; idx[k++] = base + 1; idx[k++] = base + 2; idx[k++] = base; idx[k++] = base + 2; idx[k++] = base + 3;
    }
  }
  if (!entVao) {
    entVao = ctx.createVertexArray();
    entPosBuf = ctx.createBuffer(); entColBuf = ctx.createBuffer(); entNrmBuf = ctx.createBuffer();
    entUvBuf = ctx.createBuffer(); entAlphaBuf = ctx.createBuffer(); entIdxBuf = ctx.createBuffer();
    ctx.bindVertexArray(entVao);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, entPosBuf); ctx.enableVertexAttribArray(0); ctx.vertexAttribPointer(0, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, entColBuf); ctx.enableVertexAttribArray(1); ctx.vertexAttribPointer(1, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, entNrmBuf); ctx.enableVertexAttribArray(2); ctx.vertexAttribPointer(2, 3, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, entUvBuf); ctx.enableVertexAttribArray(3); ctx.vertexAttribPointer(3, 2, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ARRAY_BUFFER, entAlphaBuf); ctx.enableVertexAttribArray(4); ctx.vertexAttribPointer(4, 1, ctx.FLOAT, false, 0, 0);
    ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, entIdxBuf);
    ctx.bindVertexArray(null);
  }
  ctx.bindVertexArray(entVao);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, entPosBuf); ctx.bufferData(ctx.ARRAY_BUFFER, pos, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, entColBuf); ctx.bufferData(ctx.ARRAY_BUFFER, col, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, entNrmBuf); ctx.bufferData(ctx.ARRAY_BUFFER, nrm, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, entUvBuf); ctx.bufferData(ctx.ARRAY_BUFFER, uvs, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, entAlphaBuf); ctx.bufferData(ctx.ARRAY_BUFFER, alphas, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, entIdxBuf); ctx.bufferData(ctx.ELEMENT_ARRAY_BUFFER, idx, ctx.STATIC_DRAW);
  ctx.bindVertexArray(null);
  entityIndexCount = idx.length;
  entityShown = list.length;
  return quads;
}

/** 把半透明四边形按质心到镜头的距离从远到近排序，只重写索引缓冲里的半透明段（不重传顶点）。 */
function sortTransparent() {
  if (!gl || transQuadCount === 0) return;
  const n = transQuadCount;
  const cx = camX, cy = camY, cz = camZ;
  const cen = transCentroids, dist = transDist, order = transOrder, out = transIdxScratch;
  const vbase = (opaqueIndexCount / 6) * 4;
  for (let i = 0; i < n; i++) {
    const dx = cen[i * 3] - cx, dy = cen[i * 3 + 1] - cy, dz = cen[i * 3 + 2] - cz;
    dist[i] = dx * dx + dy * dy + dz * dz;
    order[i] = i;
  }
  order.sort((a, b) => dist[b] - dist[a]);   // 远 → 近
  for (let i = 0; i < n; i++) {
    const base = vbase + order[i] * 4;
    const o = i * 6;
    out[o] = base; out[o + 1] = base + 1; out[o + 2] = base + 2; out[o + 3] = base; out[o + 4] = base + 2; out[o + 5] = base + 3;
  }
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, idxBuf);
  gl.bufferSubData(gl.ELEMENT_ARRAY_BUFFER, opaqueIndexCount * 4, out);
  transSorted = true;
  sortCamX = cx; sortCamY = cy; sortCamZ = cz;
}

function buildMesh() {
  if (!gl || !prog || !proj.value || !blocksCache) return;
  const blocks = blocksCache, sx = projSizeX, sy = projSizeY, sz = projSizeZ;
  if (!sx || !sy || !sz) return;
  if (proj.value.nonAir > 500000) { projError.value = '投影较大（' + proj.value.nonAir + ' 个方块），3D 预览只支持 50 万方块以内；可以缩小 Y 层范围再试。'; triangles.value = 0; return; }
  meshBuilding.value = true;
  const y0 = Math.max(0, Math.min(sy - 1, sliceFrom.value)), y1 = Math.max(y0, Math.min(sy - 1, sliceTo.value));
  const colors = proj.value.colors as number[];
  // 邻居是否为「不透明整方块」（玻璃 / 树叶 / 水 / 台阶等不参与面剔除，避免把不完整方块的面藏掉）
  const isOpaque = (x: number, y: number, z: number) => {
    if (x < 0 || y < y0 || y > y1 || z < 0 || x >= sx || z >= sz) return false;
    const p = blocks[(y * sz + z) * sx + x] - 1;
    return p >= 0 && paletteOpaque[p] === true;
  };
  let opaqueQuads = 0, transQuads = 0;
  for (let y = y0; y <= y1; y++) for (let z = 0; z < sz; z++) for (let x = 0; x < sx; x++) {
    const idx = (y * sz + z) * sx + x;
    const p = blocks[idx] - 1;
    if (p < 0 || paletteAir[p] !== false) continue;
    const boxes = paletteBoxes[p] || CUBE_BOX;
    const translucent = (paletteAlpha[p] ?? 1) < 1;
    for (const bx of boxes) for (let f = 0; f < 6; f++) {
      const [nx, ny, nz] = FACES[f];
      if (isOpaque(x + nx, y + ny, z + nz)) continue;
      if (translucent) transQuads++; else opaqueQuads++;
    }
  }
  // 实体标记盒（独立缓冲；返回四边形数）
  const entQuads = buildEntityMesh(y0, y1, sx, sz);
  opaqueIndexCount = opaqueQuads * 6;
  transQuadCount = transQuads;
  transCentroids = new Float32Array(transQuads * 3);
  transOrder = new Uint32Array(transQuads);
  transDist = new Float32Array(transQuads);
  transIdxScratch = new Uint32Array(transQuads * 6);
  transSorted = false; sortCamX = NaN; sortCamY = NaN; sortCamZ = NaN;
  const quads = opaqueQuads + transQuads;
  if (quads === 0 && entQuads === 0) { indexCount = 0; opaqueIndexCount = 0; transQuadCount = 0; triangles.value = 0; meshBuilding.value = false; projError.value = '这个 Y 范围里没有方块，也没有实体'; drawGl(); return; }
  triangles.value = quads * 2;
  const pos = new Float32Array(quads * 4 * 3);
  const col = new Float32Array(quads * 4 * 3);
  const nrm = new Float32Array(quads * 4 * 3);
  const uvs = new Float32Array(quads * 4 * 2);
  const alphas = new Float32Array(quads * 4);
  const idx = new Uint32Array(quads * 6);
  const useTex = !!(texAtlas && glTexVal);
  let v = 0, k = 0;                  // 不透明顶点 / 索引游标（从前向后）
  let tv = opaqueQuads * 4, tk = opaqueQuads * 6, ti = 0;   // 半透明顶点 / 索引游标（接在不透明之后）
  const ox = sx / 2, oz = sz / 2;
  for (let y = y0; y <= y1; y++) for (let z = 0; z < sz; z++) for (let x = 0; x < sx; x++) {
    const pi = (y * sz + z) * sx + x;
    const p = blocks[pi] - 1;
    if (p < 0 || paletteAir[p] !== false) continue;
    const boxes = paletteBoxes[p] || CUBE_BOX;
    const c = colors[p] >>> 0;
    const r = ((c >> 16) & 255) / 255, g = ((c >> 8) & 255) / 255, b = (c & 255) / 255;
    const tint = texTint[p] ?? 0xFFFFFF;
    const tr = ((tint >> 16) & 255) / 255, tg = ((tint >> 8) & 255) / 255, tb = (tint & 255) / 255;
    const palA = paletteAlpha[p] ?? 1;
    const translucent = palA < 1;
    for (const bx of boxes) {
      const bx0 = bx[0], by0 = bx[1], bz0 = bx[2], bx1 = bx[3], by1 = bx[4], bz1 = bx[5];
      const dx = bx1 - bx0, dy = by1 - by0, dz = bz1 - bz0;
      for (let f = 0; f < 6; f++) {
        const [nx, ny, nz, corners] = FACES[f];
        if (isOpaque(x + nx, y + ny, z + nz)) continue;
        const shade = ny === 1 ? 1.0 : ny === -1 ? 0.62 : ny !== 0 ? 0.82 : (nz !== 0 ? 0.76 : 0.88);
        const slot = f === 0 ? 1 : f === 1 ? 2 : 0;   // 顶 / 底 / 侧面
        const kTile = p * 3 + slot;
        const tc = kTile % ATLAS_COLS, trw = Math.floor(kTile / ATLAS_COLS);
        // 不透明四边形写在前段，半透明写在后段（之后整段先画不透明、再画半透明）
        let wv = translucent ? tv : v;
        const wk = translucent ? tk : k;
        let cx = 0, cy = 0, cz = 0;
        for (let q = 0; q < 4; q++) {
          const co = corners[q];
          pos[wv * 3] = x + bx0 + co[0] * dx - ox; pos[wv * 3 + 1] = y + by0 + co[1] * dy; pos[wv * 3 + 2] = z + bz0 + co[2] * dz - oz;
          if (translucent) { cx += pos[wv * 3]; cy += pos[wv * 3 + 1]; cz += pos[wv * 3 + 2]; }
          if (useTex) { col[wv * 3] = tr * shade; col[wv * 3 + 1] = tg * shade; col[wv * 3 + 2] = tb * shade; }
          else { col[wv * 3] = r * shade; col[wv * 3 + 1] = g * shade; col[wv * 3 + 2] = b * shade; }
          nrm[wv * 3] = nx; nrm[wv * 3 + 1] = ny; nrm[wv * 3 + 2] = nz;
          alphas[wv] = palA;
          let fu = 0, fv = 0;
          if (useTex) {
            if (f === 0 || f === 1) { fu = co[0]; fv = co[2]; }
            else if (f === 2 || f === 3) { fu = co[2]; fv = 1 - co[1]; }
            else { fu = co[0]; fv = 1 - co[1]; }
          }
          uvs[wv * 2] = (tc + fu) / ATLAS_COLS;
          uvs[wv * 2 + 1] = (trw + fv) / texRows;
          wv++;
        }
        const base = wv - 4;
        idx[wk] = base; idx[wk + 1] = base + 1; idx[wk + 2] = base + 2; idx[wk + 3] = base; idx[wk + 4] = base + 2; idx[wk + 5] = base + 3;
        if (translucent) {
          // 记录质心（当前相机空间同坐标）用于每帧从远到近排序
          transCentroids[ti * 3] = cx / 4; transCentroids[ti * 3 + 1] = cy / 4; transCentroids[ti * 3 + 2] = cz / 4;
          ti++; tv = wv; tk = wk + 6;
        } else { v = wv; k = wk + 6; }
      }
    }
  }
  const ctx = gl;
  ctx.bindVertexArray(vao);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, posBuf); ctx.bufferData(ctx.ARRAY_BUFFER, pos, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, colBuf); ctx.bufferData(ctx.ARRAY_BUFFER, col, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, nrmBuf); ctx.bufferData(ctx.ARRAY_BUFFER, nrm, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, uvBuf); ctx.bufferData(ctx.ARRAY_BUFFER, uvs, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ARRAY_BUFFER, alphaBuf); ctx.bufferData(ctx.ARRAY_BUFFER, alphas, ctx.STATIC_DRAW);
  ctx.bindBuffer(ctx.ELEMENT_ARRAY_BUFFER, idxBuf); ctx.bufferData(ctx.ELEMENT_ARRAY_BUFFER, idx, ctx.STATIC_DRAW);
  ctx.bindVertexArray(null);
  indexCount = idx.length;
  meshSpan = Math.max(sx, sy, sz);
  transSorted = false;
  meshBuilding.value = false;
  drawGl();
}
async function loadTextures() {
  texAtlas = null; texTint = []; texLoaded.value = 0; texMissing.value = 0; texNote.value = ''; glTexVal = null;
  const pv = proj.value; if (!pv) return;
  try {
    const res = await invoke<any>('projection.textures', { names: pv.palette, instance: instanceName.value || state.info?.selectedInstance || '' });
    if (!res?.ok) { texNote.value = res?.error || ''; return; }
    const n = (res.textures || []).length;
    if (!n) return;
    const rows = Math.max(1, Math.ceil((n * 3) / ATLAS_COLS));
    const cv = document.createElement('canvas'); cv.width = ATLAS_COLS * TILE; cv.height = rows * TILE;
    const c2 = cv.getContext('2d')!; c2.imageSmoothingEnabled = false;
    const jobs: Promise<void>[] = [];
    for (let i = 0; i < n; i++) {
      const t: any = res.textures[i] || {};
      texTint[i] = t.tint === undefined ? 0xFFFFFF : (t.tint & 0xFFFFFF);
      const urls = [t.side, t.top, t.bottom];
      for (let s = 0; s < 3; s++) {
        const url = urls[s]; if (!url) continue;
        const k = i * 3 + s; const px = (k % ATLAS_COLS) * TILE, py = Math.floor(k / ATLAS_COLS) * TILE;
        jobs.push(new Promise<void>((resolve) => {
          const im = new Image();
          im.onload = () => { try { c2.drawImage(im, px, py, TILE, TILE); } catch { /* ignore */ } resolve(); };
          im.onerror = () => resolve();
          im.src = url;
        }));
      }
    }
    await Promise.all(jobs);
    texAtlas = cv; texRows = rows; texLoaded.value = res.loaded || 0; texMissing.value = res.missing || 0;
    texNote.value = res.source ? ('来自 ' + String(res.source).split(/[\\/]/).pop()) : '';
  } catch (e: any) { texNote.value = e.message || ''; }
}

function ensureTexture() {
  if (!gl || !texAtlas) return;
  if (!glTexVal) glTexVal = gl.createTexture();
  gl.bindTexture(gl.TEXTURE_2D, glTexVal);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, texAtlas);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.bindTexture(gl.TEXTURE_2D, null);
}

function fitCamera() {
  if (!proj.value) return;
  const sx = projSizeX, sy = projSizeY, sz = projSizeZ;
  const d = Math.max(sx, sy, sz, 4);
  const fov = Math.PI / 3;
  const dist = d / (2 * Math.tan(fov / 2)) * 1.5 + d * 0.25;
  const ty = Math.min(sy, sliceTo.value + 1) / 2;
  camX = dist * 0.72; camY = ty + dist * 0.55; camZ = dist * 0.78;
  const dx = -camX, dy = ty - camY, dz = -camZ;
  yaw = Math.atan2(dx, -dz);
  pitch = Math.asin(dy / Math.hypot(dx, dy, dz));
  speedMul.value = 1;
}

function startLoop() {
  if (raf) return;
  lastT = 0;
  if (!bound) {
    window.addEventListener('keydown', onKeyDown);
    window.addEventListener('keyup', onKeyUp);
    window.addEventListener('blur', onBlur);
    document.addEventListener('pointerlockchange', onPlc);
    window.addEventListener('mousemove', onMove);
    window.addEventListener('mouseup', onUp);
    bound = true;
  }
  raf = requestAnimationFrame(frame);
}
function stopLoop() {
  if (raf) cancelAnimationFrame(raf); raf = 0;
  if (bound) {
    window.removeEventListener('keydown', onKeyDown);
    window.removeEventListener('keyup', onKeyUp);
    window.removeEventListener('blur', onBlur);
    document.removeEventListener('pointerlockchange', onPlc);
    window.removeEventListener('mousemove', onMove);
    window.removeEventListener('mouseup', onUp);
    bound = false;
  }
  keys.clear();
}
function onPlc() { pointerLocked.value = document.pointerLockElement === glcanvas.value; }
function onBlur() { keys.clear(); dragging = false; }
function typing(t: EventTarget | null) {
  const el = t as HTMLElement | null; if (!el || !el.tagName) return false;
  return ['INPUT', 'TEXTAREA', 'SELECT'].includes(el.tagName) || el.isContentEditable;
}
function onKeyDown(e: KeyboardEvent) {
  if (typing(e.target) || !proj.value) return;
  // 只有指针锁定或画布获得焦点时才响应，避免在页面别处打字时误触
  const active = document.pointerLockElement === glcanvas.value || document.activeElement === glcanvas.value;
  if (!active) return;
  if (e.code === 'KeyR' || e.code === 'Home') { fitCamera(); e.preventDefault(); return; }   // 重置到初始视角
  if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'Space', 'ShiftLeft', 'ShiftRight', 'KeyE', 'KeyQ', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(e.code)) {
    keys.add(e.code); e.preventDefault();
  }
}
function onKeyUp(e: KeyboardEvent) { keys.delete(e.code); }
function onDown(ev: MouseEvent) {
  if (ev.button !== 0) return;
  const cv = glcanvas.value; if (!cv) return;
  cv.focus();
  dragging = true; lastMouse = { x: ev.clientX, y: ev.clientY };
  try { cv.requestPointerLock(); } catch { /* ignore */ }
}
function onMove(ev: MouseEvent) {
  if (!proj.value) return;
  if (document.pointerLockElement === glcanvas.value) {
    yaw += (ev.movementX || 0) * 0.0022;
    pitch = Math.max(-1.5, Math.min(1.5, pitch - (ev.movementY || 0) * 0.0022));
  } else if (dragging) {
    yaw += (ev.clientX - lastMouse.x) * 0.004;
    pitch = Math.max(-1.5, Math.min(1.5, pitch - (ev.clientY - lastMouse.y) * 0.004));
    lastMouse = { x: ev.clientX, y: ev.clientY };
  }
}
function onUp() { dragging = false; }

function perspective(fov: number, aspect: number, near: number, far: number): Float32Array {
  const f = 1 / Math.tan(fov / 2), nf = 1 / (near - far);
  return new Float32Array([f / aspect, 0, 0, 0, 0, f, 0, 0, 0, 0, (far + near) * nf, -1, 0, 0, 2 * far * near * nf, 0]);
}
function lookAt(ex: number, ey: number, ez: number, cx: number, cy: number, cz: number): Float32Array {
  let zx = ex - cx, zy = ey - cy, zz = ez - cz;
  let l = Math.hypot(zx, zy, zz) || 1; zx /= l; zy /= l; zz /= l;
  let xx = zz, xz = -zx; // up = (0,1,0) → x = up × z = (zz, 0, -zx)（归一化后）
  l = Math.hypot(xx, xz) || 1; xx /= l; xz /= l;
  const xy = 0;
  const yx = zy * xz - zz * xy, yy = zz * xx - zx * xz, yz = zx * xy - zy * xx;
  return new Float32Array([
    xx, yx, zx, 0, xy, yy, zy, 0, xz, yz, zz, 0,
    -(xx * ex + xy * ey + xz * ez), -(yx * ex + yy * ey + yz * ez), -(zx * ex + zy * ey + zz * ez), 1,
  ]);
}

function drawGl() {
  const cv = glcanvas.value;
  if (!gl || !prog || !cv) return;
  resizeGl();
  gl.viewport(0, 0, cv.width, cv.height);
  gl.clearColor(0.80, 0.86, 0.93, 1);
  gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
  if (indexCount === 0 && entityIndexCount === 0) return;
  const aspect = cv.width / Math.max(1, cv.height);
  const span = meshSpan || 16;
  const projM = perspective(Math.PI / 3, aspect, Math.max(0.05, span / 2000), Math.max(400, span * 8));
  const cp = Math.cos(pitch), sp = Math.sin(pitch), sy = Math.sin(yaw), cy = Math.cos(yaw);
  const fx = sy * cp, fy = sp, fz = -cy * cp;
  const viewM = lookAt(camX, camY, camZ, camX + fx, camY + fy, camZ + fz);
  gl.useProgram(prog);
  gl.uniformMatrix4fv(gl.getUniformLocation(prog, 'uProj'), false, projM);
  gl.uniformMatrix4fv(gl.getUniformLocation(prog, 'uView'), false, viewM);
  gl.uniform3f(gl.getUniformLocation(prog, 'uCam'), camX, camY, camZ);
  gl.uniform1f(gl.getUniformLocation(prog, 'uSpan'), span);
  if (glTexVal) { gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, glTexVal); gl.uniform1i(gl.getUniformLocation(prog, 'uTex'), 0); }
  gl.uniform1f(gl.getUniformLocation(prog, 'uUseTex'), glTexVal && texAtlas ? 1 : 0);
  // ① 不透明方块（写深度）
  gl.depthMask(true);
  gl.bindVertexArray(vao);
  if (opaqueIndexCount > 0) gl.drawElements(gl.TRIANGLES, opaqueIndexCount, gl.UNSIGNED_INT, 0);
  // ② 实体标记盒（独立 VAO，不采样贴图）
  if (entityIndexCount > 0 && entVao) {
    gl.uniform1f(gl.getUniformLocation(prog, 'uUseTex'), 0);
    gl.bindVertexArray(entVao);
    gl.drawElements(gl.TRIANGLES, entityIndexCount, gl.UNSIGNED_INT, 0);
    gl.bindVertexArray(vao);
    gl.uniform1f(gl.getUniformLocation(prog, 'uUseTex'), glTexVal && texAtlas ? 1 : 0);
  }
  // ③ 半透明（水 / 玻璃 / 冰…）：相机移动后按质心到镜头的距离从远到近重排索引；
  //    关闭深度写入，避免远近半透明面互相写深度导致排序失效
  if (transQuadCount > 0) {
    if (!transSorted || camX !== sortCamX || camY !== sortCamY || camZ !== sortCamZ) sortTransparent();
    gl.depthMask(false);
    gl.drawElements(gl.TRIANGLES, transQuadCount * 6, gl.UNSIGNED_INT, opaqueIndexCount * 4);
    gl.depthMask(true);
  }
  gl.bindVertexArray(null);
}

function frame(t: number) {
  raf = requestAnimationFrame(frame);
  const dt = lastT ? Math.min(0.05, (t - lastT) / 1000) : 0;
  lastT = t;
  if (keys.size) {
    // 小建筑也要走得动：最少 6 格/秒，大投影按尺寸的 1/3 线性放大（PCL-Living-Fork 的自由飞行速度也随尺度放大）
    const speed = Math.max(6, Math.max(projSizeX, projSizeY, projSizeZ, 4) / 3) * speedMul.value;
    let f = 0, rgt = 0, up = 0;
    if (keys.has('KeyW') || keys.has('ArrowUp')) f += 1;
    if (keys.has('KeyS') || keys.has('ArrowDown')) f -= 1;
    if (keys.has('KeyD') || keys.has('ArrowRight')) rgt += 1;
    if (keys.has('KeyA') || keys.has('ArrowLeft')) rgt -= 1;
    if (keys.has('Space') || keys.has('KeyE')) up += 1;
    if (keys.has('ShiftLeft') || keys.has('ShiftRight') || keys.has('KeyQ')) up -= 1;
    const cp = Math.cos(pitch), sp = Math.sin(pitch), sy2 = Math.sin(yaw), cy2 = Math.cos(yaw);
    const fx = sy2 * cp, fy = sp, fz = -cy2 * cp;
    camX += (fx * f + cy2 * rgt) * speed * dt;
    camY += (fy * f + up) * speed * dt;
    camZ += (fz * f + sy2 * rgt) * speed * dt;
  }
  drawGl();
}

function onWheel(ev: WheelEvent) {
  if (!proj.value) return;
  speedMul.value = Math.max(0.1, Math.min(10, speedMul.value * (ev.deltaY < 0 ? 1.15 : 0.87)));
}

async function loadFiles() {
  try {
    const res = await invoke<any>('projection.files', { instance: filesInstance.value || instanceName.value || '' });
    files.value = res?.ok ? (res.files || []) : [];
  } catch { files.value = []; }
}

onMounted(async () => {
  try {
    const res = await invoke<any>('instances.list');
    instances.value = res.instances || [];
  } catch { /* ignore */ }
  window.addEventListener('qc:open-projection', onOpenProjection);
  await Promise.all([load(1), loadFiles()]);
  if (state.pendingProjection) await loadPendingDrop();
  // 把滚轮挂到预览容器（用捕获阶段，不影响蓝图列表滚动）
  window.addEventListener('wheel', onStageWheel, { passive: false });
});
onUnmounted(() => {
  stopLoop();
  ro?.disconnect();
  window.removeEventListener('wheel', onStageWheel);
  window.removeEventListener('qc:open-projection', onOpenProjection);
  try { if (document.pointerLockElement === glcanvas.value) document.exitPointerLock(); } catch { /* ignore */ }
  try { gl?.getExtension('WEBGL_lose_context')?.loseContext(); } catch { /* ignore */ }
});
function onStageWheel(ev: WheelEvent) {
  if (!proj.value) return;
  const el = glwrap.value;
  if (el && ev.target instanceof Node && el.contains(ev.target)) { ev.preventDefault(); onWheel(ev); }
}
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; flex-wrap: wrap; }
.viewer-grid { display: flex; gap: 14px; align-items: flex-start; }
.viewer-card { flex: 1; min-width: 0; padding: 12px 14px 12px; display: flex; flex-direction: column; gap: 8px; }
.viewer-head { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; min-height: 26px; }
.proj-name { display: inline-flex; align-items: center; gap: 6px; font-size: 14px; font-weight: 600; max-width: 320px; }
.proj-error { color: var(--danger); display: flex; align-items: center; gap: 6px; }
.viewer-stage { position: relative; width: 100%; height: 430px; border-radius: 10px; overflow: hidden; background: #ccdbeb; cursor: grab; }
.viewer-stage:active { cursor: grabbing; }
.gl-canvas { width: 100%; height: 100%; display: block; outline: none; }
.stage-msg { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; gap: 8px; color: #234; font-size: 13px; background: rgba(204,219,235,0.7); }
.gl-hint { position: absolute; left: 50%; bottom: 12px; transform: translateX(-50%); display: inline-flex; align-items: center; gap: 6px; padding: 6px 12px; border-radius: 999px; background: rgba(15, 23, 32, 0.62); color: #fff; font-size: 11.5px; white-space: nowrap; pointer-events: none; backdrop-filter: blur(4px); }
.gl-hint.locked { background: rgba(30, 90, 50, 0.72); }
.viewer-empty { display: flex; flex-direction: column; align-items: center; gap: 8px; padding: 36px 16px 30px; text-align: center; border: 1px dashed var(--border-strong); border-radius: 10px; background: var(--surface-2); }
.viewer-bar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.side { width: 268px; flex: none; display: flex; flex-direction: column; gap: 12px; }
.side-card { padding: 14px; }
.mat-list { display: flex; flex-direction: column; gap: 3px; margin-top: 8px; }
.mat-row { display: flex; align-items: center; gap: 8px; font-size: 12px; }
.mat-color { width: 14px; height: 14px; border-radius: 4px; flex: none; border: 1px solid var(--border); }
.file-list { display: flex; flex-direction: column; gap: 2px; max-height: 180px; overflow-y: auto; }
.file-row { display: flex; align-items: center; gap: 7px; padding: 5px 6px; border: none; border-radius: 7px; background: transparent; color: var(--text); font-size: 12px; cursor: pointer; text-align: left; }
.file-row:hover { background: var(--surface-3); }
.lib-title { margin: 18px 0 8px; }
.toolbar { display: flex; align-items: center; gap: 10px; padding: 10px 14px; flex-wrap: wrap; }
.grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(250px, 1fr)); gap: 12px; }
.bp { overflow: hidden; display: flex; flex-direction: column; transition: box-shadow var(--dur) var(--ease), transform var(--dur) var(--ease); }
.bp:hover { box-shadow: var(--shadow-2); }
.bp-cover { height: 120px; background: var(--surface-3); display: flex; align-items: center; justify-content: center; color: var(--text-3); overflow: hidden; }
.bp-cover img { width: 100%; height: 100%; object-fit: cover; }
.bp-body { padding: 12px 14px 14px; display: flex; flex-direction: column; gap: 2px; flex: 1; }
.bp-title { font-size: 13.5px; font-weight: 600; }
.bp-desc { font-size: 12px; color: var(--text-3); line-height: 1.55; margin-top: 6px; flex: 1; }
.bp-actions { display: flex; gap: 6px; margin-top: 10px; }
.pager { display: flex; align-items: center; justify-content: center; gap: 12px; padding: 16px 0; }
.note { margin-top: 14px; padding: 14px 16px; }
.note-list { margin: 8px 0 0; padding-left: 18px; display: flex; flex-direction: column; gap: 4px; line-height: 1.7; }
@media (max-width: 1100px) { .viewer-grid { flex-direction: column; } .side { width: 100%; flex-direction: row; flex-wrap: wrap; } .side-card { flex: 1; min-width: 240px; } }
</style>
