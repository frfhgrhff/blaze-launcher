<template>
  <div class="page chunk">
    <div class="head">
      <div>
        <div class="page-title">区块编辑</div>
        <div class="page-sub">左键选中区块 · 右键已选中的区块打开操作菜单 · 所有操作都会真实写入存档（写前自动备份）</div>
      </div>
    </div>

    <div class="card toolbar">
      <label class="ctrl"><span class="tiny muted">实例</span>
        <select v-model="instanceName" class="select" style="width: 170px" @change="onInstanceChange">
          <option value="">选择实例</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }}</option>
        </select>
      </label>
      <label class="ctrl"><span class="tiny muted">存档</span>
        <select v-model="worldName" class="select" style="width: 200px" @change="load">
          <option value="">选择存档</option>
          <optgroup v-if="importedWorlds.length" label="导入的存档（不依赖实例）">
            <option v-for="w in importedWorlds" :key="w.folder" :value="w.folder">{{ w.name }} · 导入</option>
          </optgroup>
          <optgroup v-if="worlds.length" label="实例里的存档">
            <option v-for="w in worlds" :key="w.folder" :value="w.folder">{{ w.name }} · {{ w.version || '' }}</option>
          </optgroup>
        </select>
      </label>
      <button class="btn" :disabled="loading || busy" title="直接选一个存档文件夹（含 level.dat），不需要对应的版本已安装" @click="importWorld"><Icon name="folder" :size="14" /> 导入存档…</button>
      <label class="ctrl"><span class="tiny muted">维度</span>
        <select v-model.number="dim" class="select" @change="load">
          <option :value="0">主世界</option>
          <option :value="-1">下界</option>
          <option :value="1">末地</option>
        </select>
      </label>
      <label class="ctrl"><span class="tiny muted">Y 范围</span>
        <div class="row" style="gap: 4px">
          <input v-model.number="yMin" class="input num" style="width: 68px" type="number" />
          <span class="muted">~</span>
          <input v-model.number="yMax" class="input num" style="width: 68px" type="number" />
        </div>
      </label>
      <div class="grow"></div>
      <button class="btn" :disabled="!worldName || loading" @click="load"><Icon name="refresh" :size="14" :class="{ spin: loading }" /> 刷新</button>
      <button class="btn" :disabled="!canUndo || busy" @click="undo"><Icon name="undo" :size="14" /> 撤销</button>
    </div>

    <div v-if="!worldName && !loading" class="empty card" style="margin-top: 12px">
      <div class="empty-icon"><Icon name="layers" :size="20" /></div>
      <div class="empty-title">先选一个存档，或直接导入存档文件夹</div>
      <div class="tiny">编辑的是存档 region/*.mca 里真实存在的区块。可以选实例里的存档，也可以点「导入存档…」直接打开任意 Java 版存档（不需要对应的版本已安装）。</div>
    </div>

    <div v-else class="editor">
      <div class="card map-card">
        <div class="map-toolbar">
          <span class="tiny muted">已加载 <b class="num">{{ chunks.length }}</b> 个区块</span>
          <span class="tiny muted">缩放</span>
          <button class="btn sm" @click="zoomBy(1.25)"><Icon name="plus" :size="13" /></button>
          <button class="btn sm" @click="zoomBy(0.8)"><Icon name="minus" :size="13" /></button>
          <button class="btn sm" @click="fitView">适应窗口</button>
          <span class="tiny muted">滚轮缩放 · 中键或空白处拖动平移 · 左键拖动框选</span>
          <div class="grow"></div>
          <span v-if="busy" class="chip accent"><Icon name="refresh" :size="12" class="spin" /> {{ busyText }}</span>
        </div>
        <div class="canvas-wrap" ref="wrap" @contextmenu.prevent>
          <canvas ref="canvas" @mousedown="onDown" @mousemove="onMove" @mouseup="onUp" @mouseleave="onLeave" @wheel.prevent="onWheel"></canvas>
          <div v-if="loading" class="map-overlay"><Icon name="refresh" :size="16" class="spin" /> 正在读取区块…</div>
          <div v-else-if="loadError" class="map-overlay error">{{ loadError }}</div>
          <div v-else-if="!chunks.length" class="map-overlay">这个维度还没有生成过区块</div>
        </div>
        <div class="map-foot tiny muted">
          <span v-if="hoverChunk">X {{ hoverChunk.x }} · Z {{ hoverChunk.z }}（方块 X {{ hoverChunk.x * 16 }}–{{ hoverChunk.x * 16 + 15 }}, Z {{ hoverChunk.z * 16 }}–{{ hoverChunk.z * 16 + 15 }}）</span>
          <span v-else>把鼠标移到区块上查看坐标</span>
          <span class="grow"></span>
          <span v-if="selection.size">已选 <b class="num">{{ selection.size }}</b> 个区块</span>
          <span v-if="clipboard" class="chip accent">剪贴板：{{ clipboard.count }} 个区块（{{ clipboard.sizeX }}×{{ clipboard.sizeZ }}）</span>
        </div>
      </div>

      <aside class="side">
        <div class="card side-card">
          <div class="section-title"><Icon name="mouse-pointer" :size="15" /> 操作</div>
          <div class="help-list tiny muted">
            <div><b>左键点击</b> 选中区块；按住左键拖动可框选多个。</div>
            <div><b>右键已选中区块</b> 打开菜单：重新生成 / 替换为空气 / 复制 / 剪切 / 粘贴。</div>
            <div>操作会写入存档的 region/*.mca，写前自动备份到存档目录。</div>
          </div>
          <div class="row wrap" style="margin-top: 10px; gap: 6px">
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('regen')"><Icon name="refresh" :size="13" /> 重新生成</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('air')"><Icon name="wind" :size="13" /> 替换为空气</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('copy')"><Icon name="copy" :size="13" /> 复制</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('cut')"><Icon name="scissors" :size="13" /> 剪切</button>
            <button class="btn sm" :disabled="!clipboard || busy" @click="op('paste')"><Icon name="clipboard" :size="13" /> 粘贴到选区中心</button>
          </div>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="info" :size="15" /> 说明</div>
          <div class="help-list tiny muted">
            <div><b>重新生成</b>：整列（Y -64~319）时删除区块，下次进游戏按种子重新生成；Y 段不完整时只清空该段。</div>
            <div><b>替换为空气</b>：保留区块本身，把方块清成空气（整列时自动保留区块，不会删掉）。</div>
            <div><b>复制 / 剪切 / 粘贴</b>：只处理 Y 范围内的 section；粘贴以右键点的区块为锚点。</div>
          </div>
        </div>

        <div v-if="lastMessage" class="card side-card last-msg">
          <div class="section-title"><Icon name="check" :size="15" /> 上次操作</div>
          <div class="tiny" style="margin-top: 6px; line-height: 1.65">{{ lastMessage }}</div>
        </div>
      </aside>
    </div>

    <!-- 右键菜单 -->
    <Teleport to="body">
      <Transition name="fade">
        <div v-if="menu.open" class="ctx-menu card raised" :style="{ left: menu.x + 'px', top: menu.y + 'px' }" @mousedown.stop>
          <div class="ctx-title tiny muted">已选中 {{ selection.size }} 个区块 · X {{ menu.chunkX }} Z {{ menu.chunkZ }}</div>
          <button class="ctx-item" @click="op('regen')"><Icon name="refresh" :size="15" /> 重新生成</button>
          <button class="ctx-item" @click="op('air')"><Icon name="wind" :size="15" /> 替换为空气</button>
          <div class="ctx-sep"></div>
          <button class="ctx-item" @click="op('copy')"><Icon name="copy" :size="15" /> 复制</button>
          <button class="ctx-item" @click="op('cut')"><Icon name="scissors" :size="15" /> 剪切</button>
          <button class="ctx-item" :disabled="!clipboard" @click="op('paste')"><Icon name="clipboard" :size="15" /> 粘贴到此处</button>
          <div class="ctx-sep"></div>
          <button class="ctx-item" :disabled="!canUndo" @click="undo"><Icon name="undo" :size="15" /> 撤销上一步</button>
        </div>
      </Transition>
    </Teleport>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const worlds = ref<any[]>([]);
const importedWorlds = ref<any[]>([]);
const worldName = ref('');
const dim = ref(0);
const yMin = ref(-64);
const yMax = ref(319);

const chunks = ref<any[]>([]);
const chunkMap = new Map<string, any>();
const bounds = ref({ minX: 0, maxX: 0, minZ: 0, maxZ: 0 });
const canUndo = ref(false);
const undoDepth = ref(0);
const loading = ref(false);
const loadError = ref('');
const busy = ref(false);
const busyText = ref('');
const lastMessage = ref('');
const clipboard = ref<any>(null);
const selection = reactive(new Set<string>());
const hoverChunk = ref<any>(null);

const canvas = ref<HTMLCanvasElement | null>(null);
const wrap = ref<HTMLElement | null>(null);

// 视图变换：每区块像素 + 平移
let cell = 10;
let panX = 0, panY = 0;
let dpr = window.devicePixelRatio || 1;

// 交互状态
type DragMode = 'none' | 'select' | 'pan';
let dragMode: DragMode = 'none';
let dragStart = { x: 0, y: 0, cx: 0, cz: 0 };
let dragAnchor: { x: number; z: number } | null = null;
let panStart = { x: 0, y: 0 };
let moved = false;

const menu = reactive({ open: false, x: 0, y: 0, chunkX: 0, chunkZ: 0 });

function key(x: number, z: number) { return x + ',' + z; }
function chunkAt(cx: number, cz: number) { return chunkMap.get(key(cx, cz)); }

function setChunks(list: any[]) {
  chunks.value = list || [];
  chunkMap.clear();
  for (const c of chunks.value) chunkMap.set(key(c.x, c.z), c);
  if (chunks.value.length) {
    // 逐项求最值：Math.min(...xs) 在 10 万级区块的大世界上会超出调用栈参数上限
    let minX = Infinity, maxX = -Infinity, minZ = Infinity, maxZ = -Infinity;
    for (const c of chunks.value) {
      if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x;
      if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
    }
    bounds.value = { minX, maxX, minZ, maxZ };
  }
  draw();
}

// ---------------- 绘制 ----------------

function resizeCanvas() {
  const el = canvas.value, w = wrap.value;
  if (!el || !w) return;
  dpr = window.devicePixelRatio || 1;
  const rect = w.getBoundingClientRect();
  el.width = Math.max(1, Math.round(rect.width * dpr));
  el.height = Math.max(1, Math.round(rect.height * dpr));
  el.style.width = rect.width + 'px';
  el.style.height = rect.height + 'px';
  draw();
}

function fitView() {
  const w = wrap.value;
  if (!w || !chunks.value.length) return;
  const rect = w.getBoundingClientRect();
  const cols = bounds.value.maxX - bounds.value.minX + 1;
  const rows = bounds.value.maxZ - bounds.value.minZ + 1;
  cell = Math.max(1.5, Math.min((rect.width - 20) / cols, (rect.height - 20) / rows, 26));
  panX = Math.round((rect.width - cols * cell) / 2);
  panY = Math.round((rect.height - rows * cell) / 2);
  draw();
}

function zoomBy(f: number) {
  const w = wrap.value; if (!w) return;
  const rect = w.getBoundingClientRect();
  const cx = rect.width / 2, cy = rect.height / 2;
  const beforeX = (cx - panX) / cell, beforeY = (cy - panY) / cell;
  cell = Math.max(0.8, Math.min(cell * f, 48));
  panX = cx - beforeX * cell;
  panY = cy - beforeY * cell;
  draw();
}

function draw() {
  const el = canvas.value;
  if (!el) return;
  const ctx = el.getContext('2d');
  if (!ctx) return;
  const W = el.width, H = el.height;
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.clearRect(0, 0, W, H);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

  const cssW = el.width / dpr, cssH = el.height / dpr;
  // 背景
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue('--surface-2').trim() || '#f6f8fa';
  ctx.fillRect(0, 0, cssW, cssH);

  if (!chunks.value.length) return;

  // 只画可见范围内的区块
  const minCx = Math.floor((0 - panX) / cell) + bounds.value.minX;
  const maxCx = Math.ceil((cssW - panX) / cell) + bounds.value.minX;
  const minCz = Math.floor((0 - panY) / cell) + bounds.value.minZ;
  const maxCz = Math.ceil((cssH - panY) / cell) + bounds.value.minZ;

  const size = Math.max(cell, 0.8);
  for (let cz = Math.max(minCz, bounds.value.minZ); cz <= Math.min(maxCz, bounds.value.maxZ); cz++) {
    for (let cx = Math.max(minCx, bounds.value.minX); cx <= Math.min(maxCx, bounds.value.maxX); cx++) {
      const c = chunkMap.get(key(cx, cz));
      if (!c) continue;
      const argb = (c.color >>> 0);
      const r = (argb >> 16) & 255, g = (argb >> 8) & 255, b = argb & 255;
      ctx.fillStyle = `rgb(${r},${g},${b})`;
      const sx = panX + (cx - bounds.value.minX) * cell;
      const sy = panY + (cz - bounds.value.minZ) * cell;
      ctx.fillRect(sx, sy, Math.ceil(size) + 0.4, Math.ceil(size) + 0.4);
    }
  }

  // 网格线（放大时才画，避免糊成一片）
  if (cell >= 7) {
    ctx.strokeStyle = 'rgba(0,0,0,0.16)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let cx = Math.max(minCx, bounds.value.minX); cx <= Math.min(maxCx, bounds.value.maxX) + 1; cx++) {
      const sx = Math.round(panX + (cx - bounds.value.minX) * cell) + 0.5;
      ctx.moveTo(sx, Math.max(0, panY)); ctx.lineTo(sx, Math.min(cssH, panY + (bounds.value.maxZ - bounds.value.minZ + 1) * cell));
    }
    for (let cz = Math.max(minCz, bounds.value.minZ); cz <= Math.min(maxCz, bounds.value.maxZ) + 1; cz++) {
      const sy = Math.round(panY + (cz - bounds.value.minZ) * cell) + 0.5;
      ctx.moveTo(Math.max(0, panX), sy); ctx.lineTo(Math.min(cssW, panX + (bounds.value.maxX - bounds.value.minX + 1) * cell), sy);
    }
    ctx.stroke();
  }

  // 已选区块
  if (selection.size) {
    ctx.fillStyle = 'rgba(59,130,246,0.28)';
    ctx.strokeStyle = '#3b82f6';
    ctx.lineWidth = 1.5;
    for (const k of selection) {
      const [sx0, sz0] = k.split(',').map(Number);
      const sx = panX + (sx0 - bounds.value.minX) * cell;
      const sy = panY + (sz0 - bounds.value.minZ) * cell;
      ctx.fillRect(sx, sy, size, size);
      ctx.strokeRect(sx + 0.75, sy + 0.75, Math.max(1, size - 1.5), Math.max(1, size - 1.5));
    }
  }

  // 悬停
  if (hoverChunk.value) {
    const h = hoverChunk.value;
    ctx.strokeStyle = 'rgba(255,255,255,0.9)';
    ctx.lineWidth = 1.5;
    ctx.strokeRect(panX + (h.x - bounds.value.minX) * cell + 0.75, panY + (h.z - bounds.value.minZ) * cell + 0.75, Math.max(1, size - 1.5), Math.max(1, size - 1.5));
  }
}

// ---------------- 鼠标交互 ----------------

function localPos(ev: MouseEvent) {
  const r = wrap.value!.getBoundingClientRect();
  return { x: ev.clientX - r.left, y: ev.clientY - r.top };
}
function chunkAtScreen(px: number, py: number) {
  const cx = bounds.value.minX + Math.floor((px - panX) / cell);
  const cz = bounds.value.minZ + Math.floor((py - panY) / cell);
  return { x: cx, z: cz };
}

function onWheel(ev: WheelEvent) {
  const p = localPos(ev);
  const beforeX = (p.x - panX) / cell, beforeY = (p.y - panY) / cell;
  cell = Math.max(0.8, Math.min(cell * (ev.deltaY < 0 ? 1.15 : 0.87), 48));
  panX = p.x - beforeX * cell;
  panY = p.y - beforeY * cell;
  draw();
}

function onDown(ev: MouseEvent) {
  if (loading.value) return;
  menu.open = false;
  const p = localPos(ev);

  if (ev.button === 1) {
    ev.preventDefault();
    dragMode = 'pan'; panStart = { x: p.x - panX, y: p.y - panY };
    window.addEventListener('mousemove', onWindowMove);
    window.addEventListener('mouseup', onWindowUp);
    return;
  }

  if (ev.button === 2) {
    // 右键：如果点在未选中的区块上，先把它选中，再弹出菜单
    const c = chunkAtScreen(p.x, p.y);
    if (chunkAt(c.x, c.z)) {
      if (!selection.has(key(c.x, c.z))) { selection.clear(); selection.add(key(c.x, c.z)); }
      menu.chunkX = c.x; menu.chunkZ = c.z;
      menu.x = ev.clientX; menu.y = ev.clientY;
      menu.open = true;
      draw();
    }
    return;
  }

  if (ev.button !== 0) return;
  const c = chunkAtScreen(p.x, p.y);
  const exists = !!chunkAt(c.x, c.z);
  dragMode = 'select';
  dragStart = { x: p.x, y: p.y, cx: c.x, cz: c.z };
  dragAnchor = exists ? { x: c.x, z: c.z } : null;
  moved = false;
  if (!exists) {
    // 空白处按下：准备平移（如果没拖动则视为取消选择）
    selection.clear();
  }
  window.addEventListener('mousemove', onWindowMove);
  window.addEventListener('mouseup', onWindowUp);
}

function onMove(ev: MouseEvent) {
  if (loading.value) return;
  const p = localPos(ev);
  const c = chunkAtScreen(p.x, p.y);
  const prev = hoverChunk.value;
  hoverChunk.value = chunkAt(c.x, c.z) || null;
  if (!prev || !hoverChunk.value || prev.x !== hoverChunk.value.x || prev.z !== hoverChunk.value.z) draw();
}

function onLeave() { hoverChunk.value = null; draw(); }

function onWindowMove(ev: MouseEvent) {
  if (dragMode === 'none') return;
  const w = wrap.value; if (!w) return;
  const r = w.getBoundingClientRect();
  const px = ev.clientX - r.left, py = ev.clientY - r.top;

  if (dragMode === 'pan') {
    panX = px - panStart.x; panY = py - panStart.y;
    draw();
    return;
  }

  if (dragMode === 'select') {
    if (Math.abs(px - dragStart.x) > 3 || Math.abs(py - dragStart.y) > 3) moved = true;
    if (!dragAnchor) {
      // 空白处拖动 = 平移
      if (moved) { panX += px - dragStart.x; panY += py - dragStart.y; dragStart.x = px; dragStart.y = py; draw(); }
      return;
    }
    const c2 = chunkAtScreen(px, py);
    selection.clear();
    const x0 = Math.min(dragAnchor.x, c2.x), x1 = Math.max(dragAnchor.x, c2.x);
    const z0 = Math.min(dragAnchor.z, c2.z), z1 = Math.max(dragAnchor.z, c2.z);
    for (const ch of chunks.value) {
      if (ch.x >= x0 && ch.x <= x1 && ch.z >= z0 && ch.z <= z1) selection.add(key(ch.x, ch.z));
    }
    draw();
  }
}

function onUp() {
  if (dragMode === 'select' && dragAnchor) {
    if (!moved) { selection.clear(); selection.add(key(dragAnchor.x, dragAnchor.z)); }
  }
  dragMode = 'none';
  dragAnchor = null;
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
  draw();
}

function onWindowUp() {
  dragMode = 'none';
  dragAnchor = null;
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
  draw();
}

// 全局点击关闭菜单
function onDocClick() { if (menu.open) menu.open = false; }

// ---------------- 数据加载与操作 ----------------

async function loadInstances() {
  try { const res = await invoke<any>('instances.list'); instances.value = res.instances || []; } catch { /* ignore */ }
}

async function onInstanceChange() {
  worlds.value = []; worldName.value = ''; chunks.value = []; chunkMap.clear(); selection.clear();
  if (!instanceName.value) { draw(); return; }
  try {
    const res = await invoke<any>('instances.detail', { name: instanceName.value });
    worlds.value = res.worlds || [];
    if (worlds.value.length) { worldName.value = worlds.value[0].folder; await load(); }
    else draw();
  } catch (e: any) { toast(e.message, 'error'); }
}

async function importWorld() {
  if (loading.value || busy.value) return;
  try {
    const res = await invoke<any>('chunk.import');
    if (!res?.ok) { if (!res?.cancelled) toast(res.error || '导入失败', 'error', 5000); return; }
    importedWorlds.value = res.worlds || [];
    worldName.value = res.folder;
    dim.value = 0;
    toast('已导入存档：' + res.name, 'ok');
    await load();
  } catch (e: any) { toast(e.message, 'error', 5000); }
}

async function load() {
  if (!worldName.value) return;
  loading.value = true; loadError.value = ''; selection.clear(); chunks.value = []; chunkMap.clear();
  try {
    const res = await invoke<any>('chunk.load', { instance: instanceName.value, world: worldName.value, dim: dim.value });
    if (!res.ok) { loadError.value = res.error || '读取失败'; chunks.value = []; chunkMap.clear(); }
    else { setChunks(res.chunks); canUndo.value = !!res.canUndo; undoDepth.value = res.undoDepth || 0; }
    await nextTick(); fitView();
  } catch (e: any) { loadError.value = e.message; }
  finally { loading.value = false; }
}

function selectedChunks() {
  return [...selection].map((k) => k.split(',').map(Number));
}

async function op(kind: string) {
  if (busy.value) return;
  // 右键菜单触发的操作：click 冒泡到 document 之前这里还看得到 menu.open=true，先把右键点记下来再关菜单。
  const fromMenu = menu.open;
  const ctxX = menu.chunkX, ctxZ = menu.chunkZ;
  menu.open = false;
  const list = selectedChunks();
  if ((kind === 'regen' || kind === 'air' || kind === 'copy' || kind === 'cut') && !list.length) { toast('先用左键选中区块', 'info'); return; }
  if (kind === 'paste' && !clipboard.value) { toast('剪贴板是空的，先复制或剪切区块', 'info'); return; }

  let targetX = 0, targetZ = 0;
  if (kind === 'paste') {
    if (fromMenu) {
      // 右键「粘贴到此处」：锚点就是右键点的那个区块
      targetX = ctxX; targetZ = ctxZ;
    } else if (list.length) {
      // 侧栏按钮「粘贴到选区中心」：用当前选区中心，绝不能用上一次右键菜单残留的坐标
      let minX = Infinity, maxX = -Infinity, minZ = Infinity, maxZ = -Infinity;
      for (const c of list) { if (c[0] < minX) minX = c[0]; if (c[0] > maxX) maxX = c[0]; if (c[1] < minZ) minZ = c[1]; if (c[1] > maxZ) maxZ = c[1]; }
      targetX = Math.round((minX + maxX) / 2);
      targetZ = Math.round((minZ + maxZ) / 2);
    } else {
      toast('先在要粘贴的位置右键，或先用左键选中目标区块', 'info');
      return;
    }
  }

  busy.value = true; busyText.value = labelOf(kind);
  try {
    const payload: any = {
      instance: instanceName.value, world: worldName.value, dim: dim.value, op: kind,
      chunks: list, yMin: Number(yMin.value) || -64, yMax: Number(yMax.value) || 319,
    };
    if (kind === 'paste') {
      payload.targetX = targetX; payload.targetZ = targetZ;
    }
    const res = await invoke<any>('chunk.op', payload);
    if (!res.ok) { toast(res.error || (labelOf(kind) + '失败'), 'error', 5000); lastMessage.value = '✗ ' + (res.error || '失败'); return; }
    if (res.message) { toast(res.message, 'ok', 4000); lastMessage.value = res.message; }
    if (res.chunks) {
      setChunks(res.chunks);
      canUndo.value = true;
      if (kind === 'cut' || kind === 'regen' || kind === 'air') selection.clear();
    }
    if (res.clipboard !== undefined) clipboard.value = res.clipboard;
    if (kind === 'copy' || kind === 'cut') {
      try { clipboard.value = await invoke('chunk.clipboard'); } catch { /* ignore */ }
    }
    draw();
  } catch (e: any) { toast(e.message, 'error', 5000); lastMessage.value = '✗ ' + e.message; }
  finally { busy.value = false; busyText.value = ''; }
}

function labelOf(kind: string) {
  return kind === 'regen' ? '正在重新生成…' : kind === 'air' ? '正在替换为空气…' : kind === 'copy' ? '正在复制…'
    : kind === 'cut' ? '正在剪切…' : kind === 'paste' ? '正在粘贴…' : '处理中…';
}

async function undo() {
  // 导入的存档没有所属实例（instanceName 可能为空），只要求有 worldName
  if (!worldName.value || busy.value) return;
  busy.value = true; busyText.value = '正在撤销…';
  try {
    const res = await invoke<any>('chunk.undo', { instance: instanceName.value, world: worldName.value, dim: dim.value });
    if (res.ok) {
      toast(res.message || '已撤销', 'ok');
      lastMessage.value = res.message || '已撤销';
      if (res.chunks) setChunks(res.chunks);
      canUndo.value = false;
      try { const r = await invoke<any>('chunk.load', { instance: instanceName.value, world: worldName.value, dim: dim.value }); if (r.ok) { canUndo.value = !!r.canUndo; undoDepth.value = r.undoDepth || 0; } } catch { /* ignore */ }
      draw();
    } else toast(res.error || res.message || '没有可撤销的操作', 'info');
  } catch (e: any) { toast(e.message, 'error'); }
  finally { busy.value = false; busyText.value = ''; }
}

let resizeObs: ResizeObserver | null = null;

onMounted(async () => {
  document.addEventListener('click', onDocClick);
  await loadInstances();
  try { const imp = await invoke<any>('chunk.imported'); importedWorlds.value = imp?.worlds || []; } catch { /* ignore */ }
  if (instanceName.value) await onInstanceChange();
  else if (importedWorlds.value.length) { worldName.value = importedWorlds.value[0].folder; await load(); }
  try { clipboard.value = await invoke('chunk.clipboard'); } catch { /* ignore */ }
  await nextTick();
  resizeCanvas();
  if (wrap.value) {
    resizeObs = new ResizeObserver(() => { resizeCanvas(); });
    resizeObs.observe(wrap.value);
  }
});
onUnmounted(() => {
  document.removeEventListener('click', onDocClick);
  resizeObs?.disconnect();
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
});
</script>

<style scoped>
.head { margin-bottom: 14px; }
.toolbar { display: flex; align-items: flex-end; gap: 10px; padding: 10px 14px; flex-wrap: wrap; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.editor { display: flex; gap: 14px; margin-top: 12px; align-items: flex-start; }
.map-card { flex: 1; min-width: 0; padding: 10px; }
.map-toolbar { display: flex; align-items: center; gap: 8px; padding: 2px 4px 8px; flex-wrap: wrap; }
.canvas-wrap { position: relative; height: calc(100vh - 330px); min-height: 340px; border-radius: 10px; overflow: hidden; background: var(--surface-2); }
canvas { display: block; cursor: crosshair; }
.map-overlay { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; gap: 8px; background: color-mix(in srgb, var(--surface-2) 82%, transparent); color: var(--text-2); font-size: 13px; }
.map-overlay.error { color: var(--danger); }
.map-foot { display: flex; align-items: center; gap: 10px; padding: 8px 4px 2px; flex-wrap: wrap; }
.side { width: 290px; flex: none; display: flex; flex-direction: column; gap: 12px; max-height: calc(100vh - 230px); overflow-y: auto; }
.side-card { padding: 14px; }
.help-list { display: flex; flex-direction: column; gap: 6px; margin-top: 8px; line-height: 1.65; }
.help-list b { color: var(--text-2); font-weight: 600; }
.last-msg { border-color: color-mix(in srgb, var(--accent) 30%, var(--border)); }
.ctx-menu { position: fixed; z-index: 2000; min-width: 220px; padding: 6px; box-shadow: var(--shadow-3); border-radius: 12px; }
.ctx-title { padding: 6px 10px 4px; }
.ctx-item { display: flex; align-items: center; gap: 9px; width: 100%; height: 32px; padding: 0 10px; border: none; border-radius: 8px; background: transparent; color: var(--text); font-size: 12.5px; cursor: pointer; text-align: left; transition: background var(--dur-fast) var(--ease); }
.ctx-item:hover { background: var(--surface-3); }
.ctx-item:disabled { opacity: 0.45; cursor: not-allowed; }
.ctx-sep { height: 1px; background: var(--border); margin: 5px 6px; }
@media (max-width: 1100px) { .editor { flex-direction: column; } .side { width: 100%; max-height: none; } }
</style>
