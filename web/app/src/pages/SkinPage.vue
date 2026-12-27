<template>
  <div class="page skin">
    <div class="head">
      <div>
        <div class="page-title">皮肤</div>
        <div class="page-sub">内置与本地导入的皮肤 · 可旋转的 3D 角色预览（头 / 身体 / 四肢 + 第二层帽子 / 衣服 / 袖子，手臂粗细可调）+ 原始 64×64 贴图</div>
      </div>
      <div class="row" style="gap: 8px">
        <button class="btn" @click="importSkin"><Icon name="folder" :size="14" /> 导入皮肤 PNG…</button>
        <button class="btn" @click="reset"><Icon name="refresh" :size="14" /> 恢复默认</button>
      </div>
    </div>

    <div class="skin-grid">
      <div class="card preview-card">
        <div class="preview-box" :class="{ 'checker': !previewUrl }">
          <canvas v-show="previewUrl" ref="cv" class="skin-canvas" @pointerdown="onDown" @wheel.prevent="onWheel"
                  title="按住拖动旋转角色 · 滚轮缩放"></canvas>
          <div v-if="!previewUrl" class="muted tiny">选择左侧的皮肤查看预览</div>
        </div>
        <div class="row" style="margin-top: 8px; gap: 8px; align-items: center">
          <span class="tiny muted grow">拖动旋转 · 滚轮缩放</span>
          <button class="btn sm ghost" @click="resetView"><Icon name="refresh" :size="12" /> 重置视角</button>
          <button class="btn sm ghost" :class="{ soft: showRaw }" @click="showRaw = !showRaw"><Icon name="image" :size="12" /> 原始贴图</button>
        </div>
        <div v-if="showRaw && previewUrl" class="raw-box"><img :src="previewUrl" class="raw-img" alt="皮肤原始贴图" /></div>
        <div class="row" style="gap: 8px; margin-top: 8px">
          <button class="btn sm" :class="{ soft: editorOpen }" :disabled="!previewUrl" @click="toggleEditor"><Icon name="palette" :size="13" /> {{ editorOpen ? '收起像素编辑' : '像素编辑…' }}</button>
          <span class="tiny muted">64×64 像素画布 · 改完保存为新皮肤</span>
        </div>
        <div v-if="editorOpen && previewUrl" class="pixel-editor">
          <div class="row wrap edit-tools">
            <input type="color" class="color-input" v-model="paintColor" title="画笔颜色" />
            <button v-for="c in paletteColors" :key="c" class="color-swatch" :style="{ background: c }" :class="{ on: paintColor.toLowerCase() === c }" :title="c" @click="paintColor = c; eraser = false"></button>
            <button class="btn sm ghost" :class="{ soft: eraser }" title="橡皮擦：把像素擦成透明" @click="eraser = !eraser"><Icon name="x" :size="12" /> 橡皮</button>
            <button class="btn sm ghost" :disabled="!undoStack.length" @click="undoPixel"><Icon name="undo" :size="12" /> 撤销</button>
          </div>
          <div class="edit-canvas-wrap">
            <canvas ref="editCanvas" width="64" height="64" class="edit-canvas" @pointerdown="onEditDown" @pointermove="onEditMove" @pointerup="onEditUp" @pointerleave="onEditUp" @contextmenu.prevent></canvas>
          </div>
          <div class="tiny muted" style="margin: 6px 0; line-height: 1.65">左键涂色 / 擦除 · 右键吸管取色 · 默认透明像素显示为棋盘格。保存会生成新的 PNG 条目，不覆盖已有皮肤。</div>
          <div class="row" style="gap: 6px">
            <input v-model="editName" class="input grow" maxlength="40" placeholder="新皮肤名字" style="height: 30px; font-size: 12px" />
            <button class="btn sm primary" :disabled="editSaving" @click="saveEdited"><Icon name="check" :size="12" /> {{ editSaving ? '保存中…' : '保存为新皮肤' }}</button>
          </div>
        </div>
        <div style="margin-top: 10px">
          <div class="skin-name">{{ previewLabel || '—' }}</div>
          <div class="tiny muted" style="margin-top: 2px">{{ previewOrigin }}</div>
        </div>
        <div class="row" style="gap: 8px; margin-top: 12px">
          <button class="btn primary" :disabled="selected < 0 || selected === activeIndex" @click="useSkin"><Icon name="check" :size="14" /> {{ selected === activeIndex ? '当前正在使用' : '使用这个皮肤' }}</button>
          <button class="btn" :disabled="selected < 0 || busyApply" title="把获取到的正版皮肤 URL / 披风 / 模型写入当前账号" @click="applyAccount"><Icon name="user" :size="14" /> 应用到当前账号</button>
        </div>
        <div class="arm-model">
          <span class="tiny muted">手臂粗细</span>
          <div class="arm-seg">
            <button class="btn sm ghost" :class="{ soft: armModel === 'classic' }" :disabled="selected < 0 || !previewUrl" title="经典模型：手臂 4px 宽（Steve / 默认）" @click="setArmModel('classic')">粗臂 · 经典 4px</button>
            <button class="btn sm ghost" :class="{ soft: armModel === 'slim' }" :disabled="selected < 0 || !previewUrl" title="纤细模型：手臂 3px 宽（Alex）" @click="setArmModel('slim')">细臂 · Alex 3px</button>
          </div>
        </div>
        <div class="tiny muted" style="margin-top: 5px; line-height: 1.6">史蒂夫、Alex 或任何导入的皮肤都能单独切换手臂粗细；选择按皮肤记住，预览立即生效，应用到当前账号时也会带上这个模型。</div>
        <div class="row" style="gap: 8px; margin-top: 8px">
          <button class="btn" :disabled="selected < 0 || busyPack" @click="createPack"><Icon name="box" :size="14" /> {{ busyPack ? '生成中…' : '生成离线皮肤资源包' }}</button>
          <span class="tiny muted" style="align-self: center">写进当前实例的 resourcepacks</span>
        </div>
        <div class="tiny muted" style="margin-top: 10px; line-height: 1.65">支持 64×64（含第二层）或 64×32 的 PNG。离线皮肤写入游戏目录的 CustomSkinLoader 本地皮肤，正版登录时游戏仍显示正版皮肤。</div>
      </div>

      <div class="entries">
        <div class="card mojang-card">
          <div class="section-title"><Icon name="search" :size="15" /> 获取正版皮肤（按正版游戏名）</div>
          <div class="tiny muted" style="margin: 6px 0 8px; line-height: 1.7">通过 Mojang 官方接口查询该玩家的 UUID、皮肤 / 披风地址并下载皮肤 PNG，加入下方列表后可以 <b>应用到当前账号</b>（正版 / 离线账号都可以先设好皮肤信息）。</div>
          <div class="row" style="gap: 8px">
            <input v-model="mojangName" class="input grow" maxlength="16" placeholder="正版游戏名，例如 Notch" @keyup.enter="lookupMojang" />
            <button class="btn primary" :disabled="lookupBusy || !mojangName.trim()" @click="lookupMojang"><Icon name="download" :size="14" :class="{ spin: lookupBusy }" /> {{ lookupBusy ? '查询中…' : '获取皮肤' }}</button>
          </div>
          <div v-if="lookupInfo" class="tiny muted" style="margin-top: 8px; line-height: 1.7; word-break: break-all">{{ lookupInfo }}</div>
        </div>
        <div v-for="(e, i) in entries" :key="i" class="card entry" :class="{ on: i === selected, active: i === activeIndex }" @click="select(i)">
          <div class="entry-ico"><Icon name="palette" :size="17" /></div>
          <div class="grow" style="min-width: 0">
            <div class="row" style="gap: 6px"><span class="skin-name ellipsis">{{ e.label }}</span><span v-if="i === activeIndex" class="chip ok">使用中</span></div>
            <div class="tiny muted">{{ e.originText }}</div>
          </div>
        </div>
        <div v-if="!entries.length" class="empty card"><div class="empty-title">没有皮肤条目</div></div>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const entries = ref<any[]>([]);
const activeIndex = ref(-1);
const selected = ref(-1);
const previewUrl = ref('');
const previewLabel = ref('');
const previewOrigin = ref('');
const showRaw = ref(false);
const cv = ref<HTMLCanvasElement | null>(null);
const mojangName = ref('');
const lookupBusy = ref(false);
const lookupInfo = ref('');
const busyApply = ref(false);
const busyPack = ref(false);
const editorOpen = ref(false);
const editCanvas = ref<HTMLCanvasElement | null>(null);
const paintColor = ref('#3b82f6');
const eraser = ref(false);
const paletteColors = ['#1a1a1a', '#4b4b4b', '#8b8b8b', '#d9d9d9', '#ffffff', '#7a3b2e', '#b06a3b', '#e0b088', '#f2d2b6', '#3d5a80', '#2f6690', '#3a7ca5', '#2e7d32', '#4caf50', '#c62828', '#e53935', '#f9a825', '#ffd54f', '#6a1b9a', '#9c27b0'];
const undoStack = ref<ImageData[]>([]);
const editName = ref('');
const editSaving = ref(false);
/** 手臂模型：classic = 粗臂（4px，Steve）；slim = 细臂（3px，Alex）。任何皮肤都能切换，结果按皮肤保存在设置里。 */
const armModel = ref<'classic' | 'slim'>('classic');
let painting = false, lastPx = -1, lastPy = -1;

// ================= 可旋转的 3D 角色皮肤预览（Canvas 2D 软件光栅；真实 64×64 皮肤 UV） =================
let skinImg: HTMLImageElement | null = null;
let skinReady = false;
let yaw = 0.55, pitch = -0.12, zoom = 1;
let dragging = false, lastX = 0, lastY = 0;
let raf = 0;

type Tex = [number, number, number, number];
interface Part { name: string; cx: number; cy: number; cz: number; w: number; h: number; d: number; base: Record<string, Tex>; over?: Record<string, Tex>; slim?: boolean; }

// 贴图 UV：top/bottom/right(-X 面)/front/left(+X 面)/back。坐标单位 = 皮肤像素（64×64）。
const HEAD_BASE: Record<string, Tex> = { top: [8, 0, 8, 8], bottom: [16, 0, 8, 8], right: [0, 8, 8, 8], front: [8, 8, 8, 8], left: [16, 8, 8, 8], back: [24, 8, 8, 8] };
const HEAD_OVER: Record<string, Tex> = { top: [40, 0, 8, 8], bottom: [48, 0, 8, 8], right: [32, 8, 8, 8], front: [40, 8, 8, 8], left: [48, 8, 8, 8], back: [56, 8, 8, 8] };
const BODY_BASE: Record<string, Tex> = { top: [20, 16, 8, 4], bottom: [28, 16, 8, 4], right: [16, 20, 4, 12], front: [20, 20, 8, 12], left: [28, 20, 4, 12], back: [32, 20, 8, 12] };
const BODY_OVER: Record<string, Tex> = { top: [20, 32, 8, 4], bottom: [28, 32, 8, 4], right: [16, 36, 4, 12], front: [20, 36, 8, 12], left: [28, 36, 4, 12], back: [32, 36, 8, 12] };
const RARM_BASE: Record<string, Tex> = { top: [44, 16, 4, 4], bottom: [48, 16, 4, 4], right: [40, 20, 4, 12], front: [44, 20, 4, 12], left: [48, 20, 4, 12], back: [52, 20, 4, 12] };
const RARM_OVER: Record<string, Tex> = { top: [44, 32, 4, 4], bottom: [48, 32, 4, 4], right: [40, 36, 4, 12], front: [44, 36, 4, 12], left: [48, 36, 4, 12], back: [52, 36, 4, 12] };
const LARM_BASE: Record<string, Tex> = { top: [36, 48, 4, 4], bottom: [40, 48, 4, 4], right: [32, 52, 4, 12], front: [36, 52, 4, 12], left: [40, 52, 4, 12], back: [44, 52, 4, 12] };
const LARM_OVER: Record<string, Tex> = { top: [52, 48, 4, 4], bottom: [56, 48, 4, 4], right: [48, 52, 4, 12], front: [52, 52, 4, 12], left: [56, 52, 4, 12], back: [60, 52, 4, 12] };
const RLEG_BASE: Record<string, Tex> = { top: [4, 16, 4, 4], bottom: [8, 16, 4, 4], right: [0, 20, 4, 12], front: [4, 20, 4, 12], left: [8, 20, 4, 12], back: [12, 20, 4, 12] };
const RLEG_OVER: Record<string, Tex> = { top: [4, 32, 4, 4], bottom: [8, 32, 4, 4], right: [0, 36, 4, 12], front: [4, 36, 4, 12], left: [8, 36, 4, 12], back: [12, 36, 4, 12] };
const LLEG_BASE: Record<string, Tex> = { top: [20, 48, 4, 4], bottom: [24, 48, 4, 4], right: [16, 52, 4, 12], front: [20, 52, 4, 12], left: [24, 52, 4, 12], back: [28, 52, 4, 12] };
const LLEG_OVER: Record<string, Tex> = { top: [4, 48, 4, 4], bottom: [8, 48, 4, 4], right: [0, 52, 4, 12], front: [4, 52, 4, 12], left: [8, 52, 4, 12], back: [12, 52, 4, 12] };

// 细臂（Alex / slim，3px 宽）贴图 UV：手臂宽 3、厚 4，与粗臂（4×4）的展开长度不同，坐标整体前移 1px
const RARM_SLIM_BASE: Record<string, Tex> = { top: [44, 16, 3, 4], bottom: [47, 16, 3, 4], right: [40, 20, 4, 12], front: [44, 20, 3, 12], left: [47, 20, 4, 12], back: [51, 20, 3, 12] };
const RARM_SLIM_OVER: Record<string, Tex> = { top: [44, 32, 3, 4], bottom: [47, 32, 3, 4], right: [40, 36, 4, 12], front: [44, 36, 3, 12], left: [47, 36, 4, 12], back: [51, 36, 3, 12] };
const LARM_SLIM_BASE: Record<string, Tex> = { top: [36, 48, 3, 4], bottom: [39, 48, 3, 4], right: [32, 52, 4, 12], front: [36, 52, 3, 12], left: [39, 52, 4, 12], back: [43, 52, 3, 12] };
const LARM_SLIM_OVER: Record<string, Tex> = { top: [52, 48, 3, 4], bottom: [55, 48, 3, 4], right: [48, 52, 4, 12], front: [52, 52, 3, 12], left: [55, 52, 4, 12], back: [59, 52, 3, 12] };

/** 按手臂粗细返回身体部件：粗臂手臂中心 ±6、宽 4；细臂中心 ±5.5、宽 3（贴到身体两侧，不悬空）。 */
function partsFor(slim: boolean): Part[] {
  const rArm: Part = slim
    ? { name: 'rarm', cx: -5.5, cy: 18, cz: 0, w: 3, h: 12, d: 4, base: RARM_SLIM_BASE, over: RARM_SLIM_OVER }
    : { name: 'rarm', cx: -6, cy: 18, cz: 0, w: 4, h: 12, d: 4, base: RARM_BASE, over: RARM_OVER };
  const lArm: Part = slim
    ? { name: 'larm', cx: 5.5, cy: 18, cz: 0, w: 3, h: 12, d: 4, base: LARM_SLIM_BASE, over: LARM_SLIM_OVER }
    : { name: 'larm', cx: 6, cy: 18, cz: 0, w: 4, h: 12, d: 4, base: LARM_BASE, over: LARM_OVER };
  return [
    { name: 'rleg', cx: -2, cy: 6, cz: 0, w: 4, h: 12, d: 4, base: RLEG_BASE, over: RLEG_OVER },
    { name: 'lleg', cx: 2, cy: 6, cz: 0, w: 4, h: 12, d: 4, base: LLEG_BASE, over: LLEG_OVER },
    { name: 'body', cx: 0, cy: 18, cz: 0, w: 8, h: 12, d: 4, base: BODY_BASE, over: BODY_OVER },
    rArm, lArm,
    { name: 'head', cx: 0, cy: 28, cz: 0, w: 8, h: 8, d: 8, base: HEAD_BASE, over: HEAD_OVER },
  ];
}

function rot(x: number, y: number, z: number): [number, number, number] {
  const cy = Math.cos(yaw), sy = Math.sin(yaw);
  const x1 = x * cy + z * sy, z1 = -x * sy + z * cy;
  const cp = Math.cos(pitch), sp = Math.sin(pitch);
  const y2 = y * cp - z1 * sp, z2 = y * sp + z1 * cp;
  return [x1, y2, z2];
}

let pending: any[] = [];
function addFace(part: Part, uv: Record<string, Tex>, half: [number, number, number], center: [number, number, number], inflate: number, overlay: boolean) {
  const [hw, hh, hd] = [half[0] + inflate, half[1] + inflate, half[2] + inflate];
  const [xmin, xmax, ymin, ymax, zmin, zmax] = [-hw, hw, -hh, hh, -hd, hd];
  const defs: { n: [number, number, number]; p: number[][] }[] = [
    { n: [0, 0, 1], p: [[xmin, ymax, zmax], [xmax, ymax, zmax], [xmax, ymin, zmax], [xmin, ymin, zmax]] },
    { n: [0, 0, -1], p: [[xmax, ymax, zmin], [xmin, ymax, zmin], [xmin, ymin, zmin], [xmax, ymin, zmin]] },
    { n: [1, 0, 0], p: [[xmax, ymax, zmax], [xmax, ymax, zmin], [xmax, ymin, zmin], [xmax, ymin, zmax]] },
    { n: [-1, 0, 0], p: [[xmin, ymax, zmin], [xmin, ymax, zmax], [xmin, ymin, zmax], [xmin, ymin, zmin]] },
    { n: [0, 1, 0], p: [[xmin, ymax, zmin], [xmax, ymax, zmin], [xmax, ymax, zmax], [xmin, ymax, zmax]] },
    { n: [0, -1, 0], p: [[xmin, ymin, zmax], [xmax, ymin, zmax], [xmax, ymin, zmin], [xmin, ymin, zmin]] },
  ];
  for (const d of defs) {
    const rn = rot(d.n[0], d.n[1], d.n[2]);
    if (rn[2] <= 0.001) continue; // 背面剔除
    const pts = d.p.map((q) => { const r = rot(q[0], q[1], q[2]); return { x: center[0] + r[0], y: center[1] + r[1], z: r[2] + (center[2] || 0) }; });
    // 该面纹理区域
    let key = 'front';
    if (d.n[1] === 1) key = 'top'; else if (d.n[1] === -1) key = 'bottom'; else if (d.n[0] === 1) key = 'left'; else if (d.n[0] === -1) key = 'right'; else if (d.n[2] === -1) key = 'back';
    let t = uv[key]; if (!t) continue;
    if (overlay) {
      // 64×64 标准皮肤才有的第二层区域（y>=32 或 x>=32 的部分仅 64×64 有）；64×32 贴图高度只有 32 → 跳过越界区域
      if (skinImg && t[1] + t[3] > skinImg.height) continue;
    }
    pending.push({ pts, uv: t, depth: (pts[0].z + pts[1].z + pts[2].z + pts[3].z) / 4 });
  }
}

function drawSkin() {
  const canvas = cv.value; if (!canvas) return;
  const ctx = canvas.getContext('2d'); if (!ctx) return;
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const box = canvas.parentElement; const W = Math.max(200, box?.clientWidth || 268), H = 290;
  if (canvas.width !== Math.round(W * dpr) || canvas.height !== Math.round(H * dpr)) { canvas.width = Math.round(W * dpr); canvas.height = Math.round(H * dpr); }
  canvas.style.width = W + 'px'; canvas.style.height = H + 'px';
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, W, H);
  // 柔和的背景光
  const gr = ctx.createRadialGradient(W / 2, H * 0.44, 10, W / 2, H * 0.44, H * 0.58);
  gr.addColorStop(0, 'rgba(120,160,230,0.20)'); gr.addColorStop(1, 'rgba(120,160,230,0)');
  ctx.fillStyle = gr; ctx.fillRect(0, 0, W, H);
  if (!skinImg || !skinReady) return;
  const SCALE = (H / 46) * zoom;
  // 脚底在画布下方约 80% 处（皮肤坐标 y=0 是脚底，头顶 y=32）
  const cx = W / 2, cyy = H * 0.80;
  pending = [];
  for (const part of partsFor(armModel.value === 'slim')) {
    const center: [number, number, number] = [part.cx, part.cy, part.cz];
    const half: [number, number, number] = [part.w / 2, part.h / 2, part.d / 2];
    addFace(part, part.base, half, center, 0, false);
    if (part.over) addFace(part, part.over, half, center, 0.5, true);
  }
  pending.sort((a, b) => a.depth - b.depth);
  ctx.imageSmoothingEnabled = false;
  for (const q of pending) {
    const p0 = q.pts[0], p1 = q.pts[1], p2 = q.pts[2], p3 = q.pts[3];
    const X = (p: any) => cx + p.x * SCALE, Y = (p: any) => cyy - p.y * SCALE;
    // 屏幕坐标（y 向下）；p0=左上 p1=右上 p2=右下 p3=左下
    const s0 = [X(p0), Y(p0)], s1 = [X(p1), Y(p1)], s2 = [X(p2), Y(p2)], s3 = [X(p3), Y(p3)];
    const u = q.uv as Tex;
    const sw = u[2], sh = u[3];
    // 超采样：先画一个比面稍大的四边形以消除相邻面之间的细缝
    const [a, b, c, d] = [(s1[0] - s0[0]) / sw, (s1[1] - s0[1]) / sw, (s3[0] - s0[0]) / sh, (s3[1] - s0[1]) / sh];
    ctx.save();
    ctx.beginPath(); ctx.moveTo(s0[0], s0[1]); ctx.lineTo(s1[0], s1[1]); ctx.lineTo(s2[0], s2[1]); ctx.lineTo(s3[0], s3[1]); ctx.closePath();
    ctx.clip();
    ctx.setTransform(dpr * a, dpr * b, dpr * c, dpr * d, dpr * (s0[0] - a * u[0] - c * u[1]), dpr * (s0[1] - b * u[0] - d * u[1]));
    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(skinImg, 0, 0);
    ctx.restore();
    // 轻微描边让像素块边界更清晰
    ctx.strokeStyle = 'rgba(0,0,0,0.14)'; ctx.lineWidth = 0.7;
    ctx.beginPath(); ctx.moveTo(s0[0], s0[1]); ctx.lineTo(s1[0], s1[1]); ctx.lineTo(s2[0], s2[1]); ctx.lineTo(s3[0], s3[1]); ctx.closePath(); ctx.stroke();
  }
  // 地面阴影
  ctx.save(); ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  const sh = ctx.createRadialGradient(W / 2, cyy + 2, 2, W / 2, cyy + 2, 7 * SCALE);
  sh.addColorStop(0, 'rgba(0,0,0,0.20)'); sh.addColorStop(1, 'rgba(0,0,0,0)');
  ctx.fillStyle = sh; ctx.beginPath(); ctx.ellipse(W / 2, cyy + 2, 8 * SCALE, 2.3 * SCALE, 0, 0, Math.PI * 2); ctx.fill();
  ctx.restore();
}
function scheduleDraw() { if (raf) return; raf = requestAnimationFrame(() => { raf = 0; drawSkin(); }); }
function resetView() { yaw = 0.55; pitch = -0.12; zoom = 1; scheduleDraw(); }
function onDown(e: PointerEvent) {
  dragging = true; lastX = e.clientX; lastY = e.clientY;
  try { (e.currentTarget as HTMLElement).setPointerCapture(e.pointerId); } catch { /* ignore */ }
}
function onMove(e: PointerEvent) {
  if (!dragging) return;
  yaw += (e.clientX - lastX) * 0.012;
  pitch = Math.max(-1.1, Math.min(1.1, pitch + (e.clientY - lastY) * 0.01));
  lastX = e.clientX; lastY = e.clientY; scheduleDraw();
}
function onUp() { dragging = false; }
function onWheel(e: WheelEvent) { zoom = Math.max(0.55, Math.min(2.6, zoom * (e.deltaY > 0 ? 0.9 : 1.1))); scheduleDraw(); }
function loadSkinImage(url: string) {
  skinReady = false;
  const img = new Image(); skinImg = img;
  img.onload = () => { if (skinImg === img) { skinReady = true; scheduleDraw(); } };
  img.onerror = () => { skinReady = false; };
  img.src = url;
}
function onResize() { scheduleDraw(); }

function apply(res: any) {
  entries.value = res?.entries || [];
  activeIndex.value = entries.value.findIndex((e: any) => e.active);
}
async function reload() {
  try {
    const res = await invoke<any>('skin.list');
    apply(res);
    if (activeIndex.value >= 0) await select(activeIndex.value);
    else if (entries.value.length) await select(0);
  } catch (e: any) { toast(e.message, 'error'); }
}
async function select(i: number) {
  selected.value = i;
  try {
    const res = await invoke<any>('skin.preview', { index: i });
    if (res?.ok) {
      previewUrl.value = res.dataUrl || ''; previewLabel.value = res.label || ''; previewOrigin.value = res.originText || '';
      armModel.value = res.model === 'slim' ? 'slim' : 'classic';
      await nextTick(); if (previewUrl.value) loadSkinImage(previewUrl.value);
      if (editorOpen.value) { await nextTick(); initEditor(); }
    }
  } catch { /* ignore */ }
}
async function setArmModel(m: 'classic' | 'slim') {
  if (selected.value < 0 || armModel.value === m) return;
  const prev = armModel.value;
  armModel.value = m;            // 预览先行，界面立即变粗细
  scheduleDraw();
  try {
    const res = await invoke<any>('skin.setModel', { index: selected.value, model: m });
    if (!res?.ok) { armModel.value = prev; scheduleDraw(); toast(res?.error || '保存手臂粗细失败', 'error', 5000); return; }
    if (res.list) apply(res.list);
    toast(m === 'slim' ? '已切换为细臂（Alex 3px）' : '已切换为粗臂（经典 4px）', 'ok', 2500);
  } catch (e: any) { armModel.value = prev; scheduleDraw(); toast(e.message, 'error', 5000); }
}
async function useSkin() {
  if (selected.value < 0) return;
  try {
    const res = await invoke<any>('skin.set', { index: selected.value });
    if (!res?.ok) { toast(res?.error || '设置失败', 'error'); return; }
    apply(res); toast('已切换皮肤：' + (entries.value[selected.value]?.name || ''), 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}
async function reset() {
  try { const res = await invoke<any>('skin.reset'); apply(res); await reload(); toast('已恢复默认皮肤', 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function importSkin() {
  try {
    const res = await invoke<any>('skin.import');
    if (res?.ok) { apply(res); await reload(); toast('已导入皮肤', 'ok'); }
    else if (!res?.cancelled) toast(res?.error || '导入失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error'); }
}
async function lookupMojang() {
  const name = mojangName.value.trim();
  if (!name || lookupBusy.value) return;
  lookupBusy.value = true; lookupInfo.value = '';
  try {
    const res = await invoke<any>('skin.lookupMojang', { name }, 60000);
    if (!res?.ok) { lookupInfo.value = res?.error || '获取失败'; toast(lookupInfo.value, 'error', 6000); return; }
    lookupInfo.value = res.message + (res.entry?.uuid ? ` · UUID ${res.entry.uuid}` : '');
    apply(res.list);
    const idx = entries.value.findIndex((e: any) => e.label === res.entry?.label && e.name === res.entry?.name);
    if (idx >= 0) await select(idx);
    toast(res.message || '已获取正版皮肤', 'ok', 5000);
  } catch (e: any) { lookupInfo.value = e.message; toast(e.message, 'error', 6000); }
  finally { lookupBusy.value = false; }
}
async function applyAccount() {
  if (selected.value < 0 || busyApply.value) return;
  busyApply.value = true;
  try {
    const res = await invoke<any>('skin.applyAccount', { index: selected.value });
    if (!res?.ok) { toast(res?.error || '应用失败', 'error', 6000); return; }
    if (res.accounts) state.accounts = res.accounts;
    if (res.list) apply(res.list);
    toast(res.message || '已应用到当前账号', 'ok', 5000);
  } catch (e: any) { toast(e.message, 'error'); }
  finally { busyApply.value = false; }
}
async function createPack() {
  if (selected.value < 0 || busyPack.value) return;
  busyPack.value = true;
  try {
    const res = await invoke<any>('skin.pack', { index: selected.value, instance: state.info?.selectedInstance || '' }, 600000);
    if (!res?.ok) { toast(res?.error || '生成失败', 'error', 6000); return; }
    toast(res.message || '已生成离线皮肤资源包', 'ok', 7000);
  } catch (e: any) { toast(e.message, 'error'); }
  finally { busyPack.value = false; }
}

// ================= 皮肤像素编辑器（旧版 SkinEditorDialog 的新版实现）=================
function editCtx(): CanvasRenderingContext2D | null { return editCanvas.value?.getContext('2d') ?? null; }
function canvasPx(e: PointerEvent): [number, number] {
  const c = editCanvas.value!; const r = c.getBoundingClientRect();
  return [Math.max(0, Math.min(63, Math.floor((e.clientX - r.left) / r.width * 64))), Math.max(0, Math.min(63, Math.floor((e.clientY - r.top) / r.height * 64)))];
}
function toggleEditor() {
  editorOpen.value = !editorOpen.value;
  if (editorOpen.value) { editName.value = (previewLabel.value || '我的皮肤') + '-改'; nextTick(initEditor); }
}
function initEditor() {
  const ctx = editCtx(); if (!ctx) return;
  ctx.clearRect(0, 0, 64, 64); undoStack.value = [];
  if (skinImg && skinReady) {
    const h = Math.min(64, skinImg.height || 64);
    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(skinImg, 0, 0, 64, h, 0, 0, 64, h);
  }
}
function pushUndo() {
  const ctx = editCtx(); if (!ctx) return;
  undoStack.value.push(ctx.getImageData(0, 0, 64, 64));
  if (undoStack.value.length > 30) undoStack.value.shift();
}
function undoPixel() {
  const ctx = editCtx(); const snap = undoStack.value.pop(); if (ctx && snap) ctx.putImageData(snap, 0, 0);
}
function pickColorAt(x: number, y: number) {
  const ctx = editCtx(); if (!ctx) return;
  const d = ctx.getImageData(x, y, 1, 1).data;
  if (d[3] === 0) { toast('这个像素是透明的（不能取色）', 'info', 1500); return; }
  paintColor.value = '#' + [d[0], d[1], d[2]].map((v) => v.toString(16).padStart(2, '0')).join('');
  eraser.value = false;
}
function drawPx(x: number, y: number, erase: boolean) {
  const ctx = editCtx(); if (!ctx) return;
  if (erase) ctx.clearRect(x, y, 1, 1);
  else { ctx.fillStyle = paintColor.value; ctx.fillRect(x, y, 1, 1); }
}
function onEditDown(e: PointerEvent) {
  const c = editCanvas.value; if (!c || !editCtx()) return;
  const [x, y] = canvasPx(e);
  if (e.button === 2) { pickColorAt(x, y); return; }
  if (e.button !== 0) return;
  e.preventDefault(); pushUndo();
  painting = true; lastPx = x; lastPy = y;
  drawPx(x, y, eraser.value);
  try { c.setPointerCapture(e.pointerId); } catch { /* ignore */ }
}
function onEditMove(e: PointerEvent) {
  if (!painting) return;
  const [x, y] = canvasPx(e);
  let x0 = lastPx, y0 = lastPy;
  if (x === x0 && y === y0) return;
  const dx = Math.abs(x - x0), dy = Math.abs(y - y0), sx = x0 < x ? 1 : -1, sy = y0 < y ? 1 : -1;
  let err = dx - dy;
  // Bresenham 连线，快速拖动也不会出现断点
  for (let guard = 0; guard < 200; guard++) {
    drawPx(x0, y0, eraser.value);
    if (x0 === x && y0 === y) break;
    const e2 = 2 * err;
    if (e2 > -dy) { err -= dy; x0 += sx; }
    if (e2 < dx) { err += dx; y0 += sy; }
  }
  lastPx = x; lastPy = y;
}
function onEditUp(e?: PointerEvent) {
  painting = false;
  try { if (e && editCanvas.value?.hasPointerCapture(e.pointerId)) editCanvas.value.releasePointerCapture(e.pointerId); } catch { /* ignore */ }
}
async function saveEdited() {
  const c = editCanvas.value; if (!c || editSaving.value) return;
  editSaving.value = true;
  try {
    const dataUrl = c.toDataURL('image/png');
    const res = await invoke<any>('skin.saveEdited', { name: editName.value || '我的皮肤', dataUrl }, 60000);
    if (!res?.ok) { toast(res?.error || '保存失败', 'error', 6000); return; }
    apply(res.list);
    const idx = entries.value.findIndex((e: any) => e.label === res.label);
    if (idx >= 0) await select(idx);
    toast(res.message || '已保存新皮肤', 'ok', 4000);
  } catch (e: any) { toast(e.message, 'error'); }
  finally { editSaving.value = false; }
}

onMounted(() => {
  reload();
  window.addEventListener('pointermove', onMove);
  window.addEventListener('pointerup', onUp);
  window.addEventListener('resize', onResize);
});
onUnmounted(() => {
  window.removeEventListener('pointermove', onMove);
  window.removeEventListener('pointerup', onUp);
  window.removeEventListener('resize', onResize);
  if (raf) cancelAnimationFrame(raf);
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; flex-wrap: wrap; }
.skin-grid { display: flex; gap: 14px; align-items: flex-start; }
.preview-card { width: 320px; flex: none; padding: 16px; }
.preview-box { height: 290px; border-radius: 12px; border: 1px solid var(--border); display: flex; align-items: center; justify-content: center; overflow: hidden; background: linear-gradient(180deg, var(--surface-2), var(--surface)); }
.preview-box.checker, .raw-box { background: repeating-conic-gradient(var(--surface-2) 0% 25%, var(--surface-3) 0% 50%) 50% / 16px 16px; }
.skin-canvas { display: block; cursor: grab; touch-action: none; }
.skin-canvas:active { cursor: grabbing; }
.raw-box { margin-top: 8px; border-radius: 10px; border: 1px solid var(--border); padding: 8px; display: flex; justify-content: center; }
.raw-img { width: 180px; height: 180px; object-fit: contain; image-rendering: pixelated; }
.skin-name { font-size: 13.5px; font-weight: 600; }
.arm-model { display: flex; align-items: center; gap: 8px; margin-top: 10px; flex-wrap: wrap; }
.arm-seg { display: inline-flex; gap: 4px; }
.entries { flex: 1; min-width: 0; display: grid; grid-template-columns: repeat(auto-fill, minmax(240px, 1fr)); gap: 10px; }
.mojang-card { grid-column: 1 / -1; padding: 14px 16px; }
.entry { display: flex; align-items: center; gap: 10px; padding: 12px 14px; cursor: pointer; transition: border-color var(--dur) var(--ease), box-shadow var(--dur) var(--ease); }
.entry:hover { box-shadow: var(--shadow-2); }
.entry.on { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.entry-ico { width: 34px; height: 34px; border-radius: 10px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; flex: none; }
@media (max-width: 1000px) { .skin-grid { flex-direction: column; } .preview-card { width: 100%; } .entries { width: 100%; } }
.pixel-editor { margin-top: 8px; padding: 10px; border-radius: 12px; border: 1px solid var(--border); background: var(--surface-2); }
.edit-tools { gap: 5px; align-items: center; margin-bottom: 8px; }
.color-swatch { width: 18px; height: 18px; border-radius: 5px; border: 1px solid rgba(0,0,0,.18); cursor: pointer; padding: 0; }
.color-swatch.on { box-shadow: 0 0 0 2px var(--surface), 0 0 0 4px var(--accent); }
.edit-canvas-wrap { display: flex; justify-content: center; padding: 6px; border-radius: 10px; background: repeating-conic-gradient(#d8dde3 0% 25%, #f0f3f6 0% 50%) 50% / 16px 16px; }
.edit-canvas { width: 256px; height: 256px; image-rendering: pixelated; cursor: crosshair; touch-action: none; border: 1px solid var(--border); background: transparent; }</style>
