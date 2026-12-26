<template>
  <div class="app">
    <!-- ===== 标题栏 ===== -->
    <header class="titlebar">
      <div class="brand" aria-hidden="true">
        <img class="logo" src="/breeze-256.png" alt="" draggable="false" />
        <span class="brand-name">Breeze Launcher</span>
        <span v-if="state.info" class="brand-ver">{{ state.info.version }}</span>
      </div>

      <div class="drag-space" @mousedown.left="drag"></div>

      <button class="account-chip" :class="{ on: state.page === 'accounts' }" title="账号管理" @click="go('accounts')">
        <span class="avatar" :class="accountType" :style="faceStyle(currentAccount)">{{ accountInitial }}</span>
        <span class="account-name">{{ accountName }}</span>
        <span v-if="currentAccount" class="tiny muted chip-type">{{ currentAccount.type === 'microsoft' ? '正版' : '离线' }}</span>
      </button>

      <div class="win-btns" @mousedown.stop>
        <button class="win-btn" @click="win('minimize')" aria-label="最小化"><Icon name="minus" :size="16" /></button>
        <button class="win-btn" @click="win('maximize')" aria-label="最大化"><Icon name="maximize" :size="13" /></button>
        <button class="win-btn close" @click="win('close')" aria-label="关闭"><Icon name="x" :size="16" /></button>
      </div>
    </header>

    <!-- ===== 主体：只有图标侧栏 + 内容区（右栏已移除，账号 / 新闻都是独立页面） ===== -->
    <div class="body">
      <aside class="rail" aria-label="模块导航">
        <nav class="nav" @mouseleave="tip.show = false">
          <div v-show="activeIndex >= 0" class="rail-marker" :style="{ transform: `translateY(${Math.max(0, activeIndex) * 37}px)` }"></div>
          <button v-for="it in navItems" :key="it.key" class="nav-item" :class="{ active: state.page === it.key || (state.page === 'instances' && it.key === 'instances') }"
                  :aria-label="it.label" @click="go(it.key)" @mouseenter="showTip($event, it.label)" @focus="showTip($event, it.label)" @blur="tip.show = false">
            <Icon :name="it.icon" :size="19" />
            <span v-if="it.key === 'tasks' && activeTaskCount" class="nav-badge">{{ activeTaskCount }}</span>
          </button>
        </nav>

        <div class="rail-bottom" @mouseleave="tip.show = false">
          <button class="nav-item" :class="{ active: state.page === 'settings' }" aria-label="设置" @click="go('settings')" @mouseenter="showTip($event, '设置')" @focus="showTip($event, '设置')" @blur="tip.show = false">
            <Icon name="settings" :size="19" />
          </button>
        </div>
      </aside>

      <main class="content">
        <Transition name="page" mode="out-in">
          <component :is="pageComp" :key="state.page" />
        </Transition>
      </main>
    </div>

    <div v-if="tip.show" class="rail-tip" :style="{ top: tip.top + 'px' }">{{ tip.text }}</div>

    <!-- 无边框窗口的拖拽缩放边 -->
    <div v-for="e in edges" :key="e" class="resize-edge" :class="'rs-' + e" @mousedown.left="resize(e)"></div>

    <!-- ===== Toast ===== -->
    <div class="toasts">
      <TransitionGroup name="toast">
        <div v-for="t in state.toasts" :key="t.id" class="toast" :class="t.kind">
          <Icon :name="t.kind === 'ok' ? 'check' : t.kind === 'error' || t.kind === 'warn' ? 'alert' : 'info'" :size="16" />
          <span>{{ t.text }}</span>
        </div>
      </TransitionGroup>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref } from 'vue';
import Icon from './components/Icon.vue';
import { invoke, onEvent } from './bridge';
import { state, navigate, toast, refreshAccounts, initApp, homeReady, type PageKey } from './store';
import HomePage from './pages/HomePage.vue';
import InstancesPage from './pages/InstancesPage.vue';
import InstallPage from './pages/InstallPage.vue';
import DownloadPage from './pages/DownloadPage.vue';
import TasksPage from './pages/TasksPage.vue';
import SeedMapPage from './pages/SeedMapPage.vue';
import ChunkEditorPage from './pages/ChunkEditorPage.vue';
import ProjectionPage from './pages/ProjectionPage.vue';
import SettingsPage from './pages/SettingsPage.vue';
import MorePage from './pages/MorePage.vue';
import SkinPage from './pages/SkinPage.vue';
import LinkPage from './pages/LinkPage.vue';
import BedrockPage from './pages/BedrockPage.vue';
import NetEasePage from './pages/NetEasePage.vue';
import ServerPage from './pages/ServerPage.vue';
import BotPage from './pages/BotPage.vue';
import EditorPage from './pages/EditorPage.vue';
import AssistantPage from './pages/AssistantPage.vue';
import AccountsPage from './pages/AccountsPage.vue';
import NewsPage from './pages/NewsPage.vue';

const PAGES: Record<PageKey, any> = {
  home: HomePage, instances: InstancesPage, install: InstallPage, download: DownloadPage,
  tasks: TasksPage, seedmap: SeedMapPage, chunk: ChunkEditorPage, projection: ProjectionPage,
  settings: SettingsPage, more: MorePage,
  skin: SkinPage, link: LinkPage, bedrock: BedrockPage, netease: NetEasePage,
  server: ServerPage, bot: BotPage, editor: EditorPage, assistant: AssistantPage,
  accounts: AccountsPage, news: NewsPage,
};

// 全部模块直接展开在图标侧栏里（原来的「更多」页保留为兼容路由，不再占侧栏位置）
const navItems: { key: PageKey; label: string; icon: string }[] = [
  { key: 'home', label: '首页', icon: 'home' },
  { key: 'instances', label: '实例库', icon: 'library' },
  { key: 'install', label: '安装版本', icon: 'plus' },
  { key: 'download', label: '资源下载', icon: 'download' },
  { key: 'tasks', label: '下载任务', icon: 'tasks' },
  { key: 'seedmap', label: '种子地图', icon: 'map' },
  { key: 'chunk', label: '区块编辑', icon: 'layers' },
  { key: 'projection', label: '投影预览', icon: 'cube' },
  { key: 'server', label: '服务器', icon: 'server' },
  { key: 'link', label: '联机', icon: 'link' },
  { key: 'skin', label: '皮肤', icon: 'palette' },
  { key: 'bot', label: '假人 BOT', icon: 'users' },
  { key: 'netease', label: '网易服务器', icon: 'globe' },
  { key: 'bedrock', label: '基岩版', icon: 'box' },
  { key: 'editor', label: '文件编辑器', icon: 'terminal' },
  { key: 'assistant', label: 'Breez Agent', icon: 'sparkles' },
  { key: 'news', label: '新闻', icon: 'info' },
  { key: 'accounts', label: '账号管理', icon: 'user' },
];
const bootStart = performance.now();
const activeIndex = computed(() => navItems.findIndex((i) => i.key === state.page));
const edges = ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'];

const pageComp = computed(() => PAGES[state.page] || HomePage);
const activeTaskCount = computed(() => state.tasks.tasks.filter((t: any) =>
  t.state === 'running' || t.state === 'waiting' || t.state === 'paused').length);

const tip = reactive({ show: false, text: '', top: 0 });
function showTip(ev: MouseEvent | FocusEvent, text: string) {
  const r = (ev.currentTarget as HTMLElement).getBoundingClientRect();
  tip.text = text; tip.top = r.top + r.height / 2; tip.show = true;
}

function go(key: PageKey) { tip.show = false; navigate(key); }

const accounts = computed(() => state.accounts?.accounts || []);
const currentAccountId = computed(() => state.accounts?.currentId);
const currentAccount = computed(() => accounts.value.find((a: any) => a.id === currentAccountId.value));
const accountName = computed(() => currentAccount.value?.name || '未登录');
const accountInitial = computed(() => (currentAccount.value?.name || '?').slice(0, 1).toUpperCase());
const accountType = computed(() => currentAccount.value?.type || 'offline');

function faceStyle(a: any) {
  const url = a?.skinUrl;
  if (!url) return {};
  return { backgroundImage: `url("${url}")`, backgroundSize: '800% 800%', backgroundPosition: '-14.2857% -14.2857%', backgroundRepeat: 'no-repeat', color: 'transparent' };
}
async function win(action: string) { try { await invoke('win.' + action); } catch { /* ignore */ } }
function drag() { invoke('win.drag').catch(() => {}); }
function resize(edge: string) { invoke('win.resize', { edge }).catch(() => {}); }

let taskTimer = 0, polling = false;
async function refreshTasks() {
  if (polling || !state.ready) return;
  polling = true;
  try {
    const t = await invoke<any>('tasks.list');
    state.tasks = t;
    if (state.info && typeof t.gameRunning === 'boolean') {
      state.info.running = t.gameRunning; state.running = t.gameRunning; state.info.runningInstance = t.runningInstance || null;
    }
  } catch { /* ignore */ } finally { polling = false; }
}
let offDone: (() => void) | null = null;
const PROJECTION_RE = /\.(litematic|schem|schematic|nbt)$/i;
async function handleDroppedProjection(file: File) {
  const name = file.name || '';
  if (!PROJECTION_RE.test(name)) {
    toast('只支持投影 / 原理图文件（.litematic / .schem / .schematic / .nbt）', 'info', 4000);
    return;
  }
  const detail: { path?: string; name?: string; base64?: string } = { name };
  const path = (file as any).path || '';
  if (path) detail.path = path;
  else {
    const buf = new Uint8Array(await file.arrayBuffer());
    let bin = '';
    for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode.apply(null, buf.subarray(i, i + 0x8000) as any);
    detail.base64 = btoa(bin);
  }
  state.pendingProjection = detail;
  if (state.page === 'projection') window.dispatchEvent(new CustomEvent('qc:open-projection', { detail }));
  else navigate('projection');
}
function onWindowDragOver(e: DragEvent) {
  // 阻止 WebView2 把拖进来的文件当成默认导航 / 下载（之前会触发「正在下载」并落到系统文件关联打开 Axolotl）
  if (e.dataTransfer?.types?.includes('Files')) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; }
}
function onWindowDrop(e: DragEvent) {
  e.preventDefault(); e.stopPropagation();
  const files = e.dataTransfer?.files;
  if (!files || !files.length) return;
  handleDroppedProjection(files[0]).catch((err) => toast('打开拖入的投影失败：' + err.message, 'error', 5000));
}
onMounted(async () => {
  window.addEventListener('dragover', onWindowDragOver, true);
  window.addEventListener('drop', onWindowDrop, true);
  // 认证完成事件全局监听：即使不在账号页也能刷新标题栏头像
  offDone = onEvent('auth.done', async (payload) => { state.accounts = payload; });
  try { await initApp(); } catch (e: any) { toast('初始化失败：' + e.message, 'error', 6000); }
  refreshTasks();
  taskTimer = window.setInterval(refreshTasks, 700);
  notifyFirstFrameReady();
});

// 首帧门控：C# 窗口一开始是透明的，等这里发出 ui.ready 才显示（避免空白 / 白屏闪一下）。
// 时机 = 初始化完成 + 首页数据到齐（最多等 1.2 秒，拿不到也照样显示）+ DOM 更新 + 两次 rAF 确保真正画出一帧。
// rAF 在窗口不可见时可能被 Chromium 节流，所以和 120ms 定时器赛跑，绝不让「等一帧」拖住显示。
// 各阶段时间点记在 window.__qcBoot（performance.now 毫秒），方便排查启动耗时。
async function notifyFirstFrameReady() {
  const t: Record<string, number> = { start: Math.round(bootStart) };
  const cap = new Promise<void>((res) => window.setTimeout(res, 1200));
  await Promise.race([homeReady, cap]);
  t.data = Math.round(performance.now());
  await nextTick();
  t.tick = Math.round(performance.now());
  await new Promise<void>((res) => {
    const to = window.setTimeout(res, 120);
    requestAnimationFrame(() => requestAnimationFrame(() => { window.clearTimeout(to); res(); }));
  });
  t.frame = Math.round(performance.now());
  try { await invoke('ui.ready'); } catch { /* ignore */ }
  t.ack = Math.round(performance.now());
  (window as any).__qcBoot = t;
}
onUnmounted(() => {
  window.clearInterval(taskTimer); offDone?.();
  window.removeEventListener('dragover', onWindowDragOver, true);
  window.removeEventListener('drop', onWindowDrop, true);
});
</script>

<style scoped>
.app { height: 100%; display: flex; flex-direction: column; position: relative; background: var(--bg); }

/* ---------- 标题栏 ---------- */
.titlebar { height: 42px; flex: none; display: flex; align-items: center; gap: 6px; padding: 0 0 0 14px; background: var(--surface); border-bottom: 1px solid var(--border); position: relative; z-index: 5; }
.brand { display: flex; align-items: center; gap: 8px; pointer-events: none; user-select: none; }
.brand .logo { width: 26px; height: 26px; object-fit: contain; display: block; }
.brand-name { font-size: 13px; font-weight: 600; letter-spacing: 0.01em; }
.brand-ver { font-size: 10.5px; color: var(--text-3); background: var(--surface-3); border-radius: 999px; padding: 1px 7px; }
.drag-space { flex: 1; height: 100%; cursor: default; }
.account-chip { display: flex; align-items: center; gap: 8px; height: 30px; padding: 0 10px 0 4px; border-radius: 999px; border: 1px solid var(--border); background: var(--surface-2); color: var(--text); cursor: pointer; transition: background var(--dur) var(--ease), border-color var(--dur) var(--ease); max-width: 240px; }
.account-chip:hover, .account-chip.on { background: var(--surface-3); border-color: var(--border-strong); }
.account-chip:active { transform: scale(0.97); }
.account-name { font-size: 12px; font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.chip-type { margin-left: -3px; }
.avatar { width: 24px; height: 24px; border-radius: 7px; flex: none; display: inline-flex; align-items: center; justify-content: center; background: var(--surface-3); color: var(--text-2); font-size: 11.5px; font-weight: 600; image-rendering: pixelated; }
.avatar.microsoft { background: var(--accent); color: var(--text-invert); }
.win-btns { display: flex; height: 100%; margin-left: 6px; }
.win-btn { width: 46px; height: 100%; border: none; background: transparent; color: var(--text-2); display: inline-flex; align-items: center; justify-content: center; cursor: pointer; transition: background var(--dur-fast) var(--ease), color var(--dur-fast) var(--ease); }
.win-btn:hover { background: var(--surface-3); color: var(--text); }
.win-btn.close:hover { background: #e5484d; color: #fff; }

/* ---------- 主体 / 纯图标侧栏 ---------- */
.body { flex: 1; display: flex; min-height: 0; }
.rail { width: 60px; flex: none; display: flex; flex-direction: column; padding: 10px 8px 10px; background: var(--surface); border-right: 1px solid var(--border); position: relative; z-index: 3; }
.nav { position: relative; display: flex; flex-direction: column; gap: 1px; flex: 1; min-height: 0; overflow-y: auto; overflow-x: hidden; scrollbar-width: none; padding: 0 2px; }
.nav::-webkit-scrollbar { width: 0; height: 0; }
.rail-marker { position: absolute; left: 2px; right: 2px; top: 0; height: 36px; border-radius: 12px; background: var(--accent-soft); box-shadow: inset 0 0 0 1.5px color-mix(in srgb, var(--accent) 70%, transparent); transition: transform 320ms cubic-bezier(0.34, 1.4, 0.5, 1); z-index: 0; pointer-events: none; }
.nav-item { position: relative; z-index: 1; flex: none; display: inline-flex; align-items: center; justify-content: center; width: 100%; height: 36px; border: none; border-radius: 12px; background: transparent; color: var(--text-2); cursor: pointer; transition: color 200ms var(--ease), background 200ms var(--ease), transform 160ms var(--ease); }
.nav-item:hover { background: color-mix(in srgb, var(--surface-3) 70%, transparent); color: var(--text); }
.nav-item:active { transform: scale(0.92); }
.nav-item.active { color: var(--accent-text); background: transparent; }
.nav-item.active :deep(svg) { stroke-width: 2.2; }
.nav-badge { position: absolute; top: 2px; right: 2px; min-width: 15px; height: 15px; padding: 0 4px; border-radius: 8px; background: var(--accent); color: var(--text-invert); font-size: 9.5px; font-weight: 700; display: inline-flex; align-items: center; justify-content: center; }
.rail-bottom { flex: none; display: flex; flex-direction: column; gap: 1px; padding-top: 8px; border-top: 1px solid var(--border); margin-top: 6px; }
.rail-tip { position: fixed; left: 66px; transform: translateY(-50%); z-index: 999; padding: 4px 10px; border-radius: 8px; background: #1f2937; color: #fff; font-size: 12px; font-weight: 500; white-space: nowrap; pointer-events: none; box-shadow: 0 6px 18px rgba(0, 0, 0, .22); animation: tip-in 140ms var(--ease-out); }
@keyframes tip-in { from { opacity: 0; transform: translate(-6px, -50%); } to { opacity: 1; transform: translate(0, -50%); } }

.content { flex: 1; min-width: 0; position: relative; overflow: hidden; background: var(--bg); }

/* 页面切换动画 */
.page-enter-active { animation: page-in 260ms var(--ease-out); }
.page-leave-active { transition: opacity 110ms var(--ease), transform 110ms var(--ease); }
.page-leave-to { opacity: 0; transform: translateY(-4px) scale(0.992); }

/* ---------- 缩放边 ---------- */
.resize-edge { position: fixed; z-index: 50; }
.rs-n { top: 0; left: 6px; right: 6px; height: 4px; cursor: n-resize; }
.rs-s { bottom: 0; left: 6px; right: 6px; height: 4px; cursor: s-resize; }
.rs-w { left: 0; top: 6px; bottom: 6px; width: 4px; cursor: w-resize; }
.rs-e { right: 0; top: 6px; bottom: 6px; width: 4px; cursor: e-resize; }
.rs-nw { top: 0; left: 0; width: 8px; height: 8px; cursor: nw-resize; }
.rs-ne { top: 0; right: 0; width: 8px; height: 8px; cursor: ne-resize; }
.rs-sw { bottom: 0; left: 0; width: 8px; height: 8px; cursor: sw-resize; }
.rs-se { bottom: 0; right: 0; width: 8px; height: 8px; cursor: se-resize; }

/* ---------- Toast ---------- */
.toasts { position: fixed; top: 52px; left: 50%; transform: translateX(-50%); z-index: 1200; display: flex; flex-direction: column; gap: 8px; align-items: center; pointer-events: none; }
.toast { display: inline-flex; align-items: center; gap: 8px; padding: 8px 14px; border-radius: 10px; background: var(--surface); border: 1px solid var(--border); box-shadow: var(--shadow-2); font-size: 12.5px; color: var(--text); max-width: 620px; }
.toast.ok { color: var(--ok); }
.toast.warn { color: var(--warn); }
.toast.error { color: var(--danger); }
.toast-enter-active { animation: toast-in var(--dur) var(--ease-out); }
.toast-leave-active { transition: opacity var(--dur-fast) var(--ease); }
.toast-leave-to { opacity: 0; }
</style>
