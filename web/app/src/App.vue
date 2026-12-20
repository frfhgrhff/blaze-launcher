<template>
  <div class="app">
    <!-- ===== 标题栏 ===== -->
    <header class="titlebar">
      <div class="brand" aria-hidden="true">
        <!-- 左上角图标：官方旋风人（Breeze）立绘 Assets/breeze-256.png，纯装饰，不是按钮、不可点、不参与导航 -->
        <img class="logo" src="/breeze-256.png" alt="" draggable="false" />
        <span class="brand-name">Breeze Launcher</span>
        <span v-if="state.info" class="brand-ver">{{ state.info.version }}</span>
      </div>

      <div class="drag-space" @mousedown.left="drag"></div>

      <button class="account-chip" @click="accountOpen = true" title="账号">
        <span class="avatar" :class="accountType">{{ accountInitial }}</span>
        <span class="account-name">{{ accountName }}</span>
      </button>

      <div class="win-btns" @mousedown.stop>
        <button class="win-btn" @click="win('minimize')" aria-label="最小化"><Icon name="minus" :size="16" /></button>
        <button class="win-btn" @click="win('maximize')" aria-label="最大化"><Icon name="maximize" :size="13" /></button>
        <button class="win-btn close" @click="win('close')" aria-label="关闭"><Icon name="x" :size="16" /></button>
      </div>
    </header>

    <!-- ===== 主体 ===== -->
    <div class="body">
      <aside class="rail">
        <nav class="nav">
          <button v-for="it in navItems" :key="it.key" class="nav-item"
                  :class="{ active: state.page === it.key }" @click="go(it.key)">
            <Icon :name="it.icon" :size="19" />
            <span class="nav-label">{{ it.label }}</span>
            <span v-if="it.key === 'tasks' && activeTaskCount" class="nav-badge">{{ activeTaskCount }}</span>
          </button>
        </nav>

        <!-- 底部固定区：安装版本固定在设置按钮上面 -->
        <div class="rail-bottom">
          <button class="nav-item install-item" :class="{ active: state.page === 'install' }" @click="go('install')">
            <span class="install-ico"><Icon name="plus" :size="17" /></span>
            <span class="nav-label">安装版本</span>
          </button>
          <button class="nav-item" :class="{ active: state.page === 'settings' }" @click="go('settings')">
            <Icon name="settings" :size="19" />
            <span class="nav-label">设置</span>
          </button>
        </div>
      </aside>

      <main class="content">
        <Transition name="page" mode="out-in">
          <component :is="pageComp" :key="state.page" />
        </Transition>
      </main>

      <!-- ===== 右栏：账号（旧版 AccountRail 的 WebView 版本） ===== -->
      <aside class="account-rail" aria-label="账号">
        <div class="rail-title">账号</div>

        <div class="acc-card">
          <div class="acc-card-top">
            <span class="acc-face" :class="accountType" :style="faceStyle(currentAccount)">{{ accountInitial }}</span>
            <div class="grow" style="min-width: 0">
              <div class="acc-rail-name ellipsis">{{ accountName }}</div>
              <div class="tiny muted ellipsis">{{ currentAccount ? currentAccount.typeName : '未添加' }}</div>
            </div>
            <button v-if="currentAccount" class="icon-btn" title="删除账号" @click="removeAccount(currentAccount)"><Icon name="trash" :size="14" /></button>
          </div>
          <div v-if="currentAccount?.uuid" class="tiny muted mono acc-uuid">{{ currentAccount.uuid }}</div>
          <div v-if="currentAccount?.isExpired" class="chip warn" style="margin-top: 6px">令牌过期，需要重新登录</div>
          <div v-if="!currentAccount" class="tiny muted" style="margin-top: 8px">还没有账号。添加离线账号，或用微软正版登录。</div>
        </div>

        <button class="btn acc-add" @click="accountOpen = true"><Icon name="plus" :size="14" /> 添加账号</button>

        <div class="rail-sub">全部账号 <span v-if="accounts.length" class="muted num">{{ accounts.length }}</span></div>
        <div class="rail-acc-list">
          <button v-for="a in accounts" :key="a.id" class="rail-acc-row" :class="{ on: a.id === currentAccountId }"
                  :title="a.name" @click="selectAccount(a)">
            <span class="avatar" :class="a.type">{{ (a.name || '?').slice(0, 1).toUpperCase() }}</span>
            <span class="grow ellipsis">{{ a.name }}</span>
            <span class="tiny muted">{{ a.typeName }}</span>
          </button>
          <div v-if="!accounts.length" class="tiny muted" style="padding: 4px 2px">列表是空的</div>
        </div>

        <div class="grow"></div>
        <button class="btn sm ghost rail-manage" @click="accountOpen = true"><Icon name="users" :size="15" /> 账号管理</button>
      </aside>
    </div>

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

    <!-- ===== 账号面板 ===== -->
    <Modal :open="accountOpen" title="账号" :width="480" @close="accountOpen = false">
      <div class="acc-list">
        <div v-for="a in accounts" :key="a.id" class="acc-row" :class="{ current: a.id === currentAccountId }"
             @click="selectAccount(a)">
          <span class="avatar" :class="a.type">{{ (a.name || '?').slice(0, 1).toUpperCase() }}</span>
          <div class="grow">
            <div class="acc-name">{{ a.name }}
              <span class="chip" :class="a.type === 'microsoft' ? 'accent' : ''">{{ a.typeName }}</span>
              <span v-if="a.isExpired" class="chip warn">令牌过期</span>
            </div>
            <div class="tiny muted ellipsis">{{ a.uuid }}</div>
          </div>
          <button class="icon-btn" title="移除" @click.stop="removeAccount(a)"><Icon name="trash" :size="16" /></button>
        </div>
        <div v-if="!accounts.length" class="empty">
          <div class="empty-title">还没有账号</div>
          <div class="tiny">下面添加一个离线账号，或使用微软正版登录。</div>
        </div>
      </div>

      <div class="acc-section">
        <div class="section-title"><Icon name="user" :size="15" /> 添加离线账号</div>
        <div class="row" style="margin-top: 8px">
          <input v-model="offlineName" class="input grow" maxlength="16" placeholder="游戏名字（1~16 个字符）" @keyup.enter="addOffline" />
          <button class="btn" @click="addOffline">添加</button>
        </div>
      </div>

      <div class="acc-section">
        <div class="section-title"><Icon name="key" :size="15" /> 微软正版登录</div>
        <template v-if="!loginCode">
          <div class="tiny muted" style="margin: 6px 0 10px">
            <template v-if="microsoftClientId">使用设备码登录：点「开始登录」后会在浏览器打开微软页面，输入下方显示的代码即可。</template>
            <template v-else>还没有配置 Azure 应用客户端 ID。到「设置 → 账号」里填写后即可登录。</template>
          </div>
          <div class="row">
            <button class="btn primary" :disabled="!microsoftClientId || loginBusy" @click="startLogin">
              <Icon name="key" :size="15" /> 开始登录
            </button>
            <button v-if="!microsoftClientId" class="btn sm" @click="accountOpen = false; go('settings')">去设置</button>
          </div>
        </template>
        <template v-else>
          <div class="code-box">
            <div class="tiny muted">在浏览器打开 <a class="link" @click="openUrl(loginUri)">{{ loginUri }}</a> 并输入：</div>
            <div class="code">{{ loginCode }}</div>
            <div class="row" style="margin-top: 10px">
              <button class="btn sm" @click="copy(loginCode)"><Icon name="copy" :size="14" /> 复制代码</button>
              <button class="btn sm" @click="openUrl(loginUri)"><Icon name="external" :size="14" /> 打开微软登录页</button>
              <button class="btn sm ghost" @click="cancelLogin">取消</button>
            </div>
            <div class="tiny muted" style="margin-top: 8px">等待你在浏览器里完成授权…（完成后这里会自动更新）</div>
          </div>
        </template>
      </div>
    </Modal>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import Icon from './components/Icon.vue';
import Modal from './components/Modal.vue';
import { invoke, onEvent } from './bridge';
import { state, navigate, toast, refreshAccounts, initApp, type PageKey } from './store';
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

const PAGES: Record<PageKey, any> = {
  home: HomePage, instances: InstancesPage, install: InstallPage, download: DownloadPage,
  tasks: TasksPage, seedmap: SeedMapPage, chunk: ChunkEditorPage, projection: ProjectionPage,
  settings: SettingsPage, more: MorePage,
  skin: SkinPage, link: LinkPage, bedrock: BedrockPage, netease: NetEasePage,
  server: ServerPage, bot: BotPage, editor: EditorPage, assistant: AssistantPage,
};

const navItems: { key: PageKey; label: string; icon: string }[] = [
  { key: 'home', label: '首页', icon: 'home' },
  { key: 'instances', label: '实例库', icon: 'library' },
  { key: 'download', label: '资源', icon: 'download' },
  { key: 'tasks', label: '下载任务', icon: 'tasks' },
  { key: 'seedmap', label: '种子地图', icon: 'map' },
  { key: 'chunk', label: '区块编辑', icon: 'layers' },
  { key: 'projection', label: '投影', icon: 'cube' },
  { key: 'more', label: '更多', icon: 'more' },
];

const edges = ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'];

const pageComp = computed(() => PAGES[state.page] || HomePage);
const activeTaskCount = computed(() => state.tasks.tasks.filter((t: any) =>
  t.state === 'running' || t.state === 'waiting' || t.state === 'paused').length);

function go(key: PageKey) { navigate(key); }

const accountOpen = ref(false);
const offlineName = ref('');
const loginCode = ref('');
const loginUri = ref('');
const loginBusy = ref(false);

const accounts = computed(() => state.accounts?.accounts || []);
const currentAccountId = computed(() => state.accounts?.currentId);
const currentAccount = computed(() => accounts.value.find((a: any) => a.id === currentAccountId.value));
const accountName = computed(() => currentAccount.value?.name || '未登录');
const accountInitial = computed(() => (currentAccount.value?.name || '?').slice(0, 1).toUpperCase());
const accountType = computed(() => currentAccount.value?.type || 'offline');
const microsoftClientId = computed(() => state.accounts?.microsoftClientId || '');

// 正版账号有皮肤时，把 64×64 皮肤贴图的头部（8,8 起的 8×8）裁出来当头像；没有就退回首字母
function faceStyle(a: any) {
  const url = a?.skinUrl;
  if (!url) return {};
  return {
    backgroundImage: `url("${url}")`,
    backgroundSize: '800% 800%',
    backgroundPosition: '-14.2857% -14.2857%',
    backgroundRepeat: 'no-repeat',
    color: 'transparent',
  };
}

async function win(action: string) { try { await invoke('win.' + action); } catch { /* ignore */ } }
function drag() { invoke('win.drag').catch(() => {}); }
function resize(edge: string) { invoke('win.resize', { edge }).catch(() => {}); }

async function selectAccount(a: any) {
  try { state.accounts = await invoke('accounts.select', { id: a.id }); toast('已切换到 ' + a.name, 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function removeAccount(a: any) {
  try { state.accounts = await invoke('accounts.remove', { id: a.id }); toast('已移除 ' + a.name, 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function addOffline() {
  const name = offlineName.value.trim();
  if (!name) return;
  try {
    state.accounts = await invoke('accounts.addOffline', { name });
    offlineName.value = '';
    toast('已添加离线账号 ' + name, 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}

async function startLogin() {
  loginBusy.value = true;
  try {
    const info = await invoke<any>('auth.start');
    loginCode.value = info.userCode;
    loginUri.value = info.verificationUri;
    await copy(info.userCode);
    toast('已复制登录代码，请在浏览器里输入；若浏览器没有自动打开，点下面的链接', 'info', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { loginBusy.value = false; }
}
function cancelLogin() {
  loginCode.value = ''; loginUri.value = '';
  invoke('auth.cancel').catch(() => {});
}
function openUrl(url: string) { if (url) invoke('app.openUrl', { url }).catch(() => {}); }
async function copy(text: string) {
  try { await navigator.clipboard.writeText(text); return; } catch { /* 回退到 execCommand */ }
  try {
    // navigator.clipboard 不可用时用隐藏 textarea + execCommand('copy')；之前误发了一个后端不存在的 'clipboard' action
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.setAttribute('readonly', '');
    ta.style.cssText = 'position:fixed;left:-9999px;top:0;opacity:0';
    document.body.appendChild(ta);
    ta.select();
    document.execCommand('copy');
    document.body.removeChild(ta);
  } catch { /* ignore */ }
}

let offAuthDone: (() => void) | null = null;
let offAuthFail: (() => void) | null = null;

onMounted(async () => {
  offAuthDone = onEvent('auth.done', async (payload) => {
    state.accounts = payload;
    loginCode.value = ''; loginUri.value = '';
    toast('微软账号登录成功', 'ok');
  });
  offAuthFail = onEvent('auth.failed', (payload) => {
    loginCode.value = ''; loginUri.value = '';
    toast('登录失败：' + (payload?.error || '未知错误'), 'error', 6000);
  });
  try { await initApp(); } catch (e: any) { toast('初始化失败：' + e.message, 'error', 6000); }
  refreshTasks();
  taskTimer = window.setInterval(refreshTasks, 700);
});

let taskTimer = 0;
let polling = false;
async function refreshTasks() {
  if (polling || !state.ready) return;
  polling = true;
  try {
    const t = await invoke<any>('tasks.list');
    state.tasks = t;
    // 游戏是否在运行来自 LaunchService（tasks.list 新增的 gameRunning / runningInstance），
    // 不能用 t.hasActive（有下载任务在跑）来判断游戏在运行。
    if (state.info && typeof t.gameRunning === 'boolean') {
      state.info.running = t.gameRunning;
      state.running = t.gameRunning;
      state.info.runningInstance = t.runningInstance || null;
    }
  } catch { /* ignore */ }
  finally { polling = false; }
}

onUnmounted(() => { window.clearInterval(taskTimer); offAuthDone?.(); offAuthFail?.(); });
</script>

<style scoped>
.app { height: 100%; display: flex; flex-direction: column; position: relative; background: var(--bg); }

/* ---------- 标题栏 ---------- */
.titlebar {
  height: 42px; flex: none; display: flex; align-items: center; gap: 6px;
  padding: 0 0 0 14px; background: var(--surface); border-bottom: 1px solid var(--border);
  position: relative; z-index: 5;
}
.brand { display: flex; align-items: center; gap: 8px; pointer-events: none; user-select: none; }
.brand .logo { width: 26px; height: 26px; object-fit: contain; display: block; }
.brand-name { font-size: 13px; font-weight: 600; letter-spacing: 0.01em; }
.brand-ver { font-size: 10.5px; color: var(--text-3); background: var(--surface-3); border-radius: 999px; padding: 1px 7px; }
.drag-space { flex: 1; height: 100%; cursor: default; }

.account-chip {
  display: flex; align-items: center; gap: 8px; height: 30px; padding: 0 10px 0 4px;
  border-radius: 999px; border: 1px solid var(--border); background: var(--surface-2);
  color: var(--text); cursor: pointer; transition: background var(--dur) var(--ease), border-color var(--dur) var(--ease);
  max-width: 220px;
}
.account-chip:hover { background: var(--surface-3); border-color: var(--border-strong); }
.account-chip:active { transform: scale(0.97); }
.account-name { font-size: 12px; font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.avatar {
  width: 24px; height: 24px; border-radius: 50%; flex: none; display: inline-flex; align-items: center; justify-content: center;
  background: var(--surface-3); color: var(--text-2); font-size: 11.5px; font-weight: 600;
}
.avatar.microsoft { background: var(--accent); color: var(--text-invert); }

.win-btns { display: flex; height: 100%; margin-left: 6px; }
.win-btn {
  width: 46px; height: 100%; border: none; background: transparent; color: var(--text-2);
  display: inline-flex; align-items: center; justify-content: center; cursor: pointer;
  transition: background var(--dur-fast) var(--ease), color var(--dur-fast) var(--ease);
}
.win-btn:hover { background: var(--surface-3); color: var(--text); }
.win-btn:active { background: var(--surface-3); }
.win-btn.close:hover { background: #e5484d; color: #fff; }

/* ---------- 主体 ---------- */
.body { flex: 1; display: flex; min-height: 0; }
.rail {
  width: 196px; flex: none; display: flex; flex-direction: column; padding: 14px 10px 12px;
  background: var(--surface); border-right: 1px solid var(--border);
}
.nav { display: flex; flex-direction: column; gap: 2px; flex: 1; min-height: 0; overflow-y: auto; }
.nav-item {
  position: relative; display: flex; align-items: center; gap: 10px; width: 100%; height: 36px;
  padding: 0 10px; border: none; border-radius: 9px; background: transparent; color: var(--text-2);
  font-size: 13px; font-weight: 500; cursor: pointer; text-align: left;
  transition: background var(--dur) var(--ease), color var(--dur) var(--ease), transform var(--dur-fast) var(--ease);
}
.nav-item:hover { background: var(--surface-3); color: var(--text); }
.nav-item:active { transform: scale(0.985); }
.nav-item.active { background: var(--accent-soft); color: var(--accent-text); font-weight: 600; }
.nav-item.active::before {
  content: ""; position: absolute; left: -10px; top: 9px; bottom: 9px; width: 3px;
  border-radius: 0 3px 3px 0; background: var(--accent);
}
.nav-label { flex: 1; }
.nav-badge {
  min-width: 18px; height: 18px; padding: 0 5px; border-radius: 9px; background: var(--accent);
  color: var(--text-invert); font-size: 10.5px; font-weight: 600; display: inline-flex; align-items: center; justify-content: center;
}
.rail-bottom { flex: none; display: flex; flex-direction: column; gap: 2px; padding-top: 10px; border-top: 1px solid var(--border); margin-top: 8px; }
.install-item .install-ico {
  width: 26px; height: 26px; margin-left: -4px; border-radius: 8px; background: var(--accent-soft);
  color: var(--accent-text); display: inline-flex; align-items: center; justify-content: center;
  transition: background var(--dur) var(--ease);
}
.install-item.active .install-ico, .install-item:hover .install-ico { background: var(--accent); color: var(--text-invert); }

.content { flex: 1; min-width: 0; position: relative; overflow: hidden; background: var(--bg); }

/* ---------- 右栏：账号 ---------- */
.account-rail {
  width: 228px; flex: none; display: flex; flex-direction: column; gap: 8px;
  padding: 14px 12px 10px; background: var(--surface); border-left: 1px solid var(--border);
  overflow-y: auto; min-height: 0;
}
.rail-title { font-size: 11.5px; color: var(--text-3); padding: 0 2px 2px; letter-spacing: 0.03em; }
.rail-sub { font-size: 11.5px; color: var(--text-3); padding: 6px 2px 2px; display: flex; justify-content: space-between; }
.acc-card { border: 1px solid var(--border); border-radius: 11px; background: var(--surface-2); padding: 10px; }
.acc-card-top { display: flex; align-items: center; gap: 9px; }
.acc-face {
  width: 36px; height: 36px; border-radius: 8px; flex: none; display: inline-flex; align-items: center; justify-content: center;
  background-color: var(--surface-3); color: var(--text-2); font-size: 14px; font-weight: 600;
  border: 1px solid var(--border); image-rendering: pixelated;
}
.acc-face.microsoft { background-color: var(--accent-soft); color: var(--accent-text); }
.acc-face[style*="background-image"] { border-color: transparent; }
.acc-rail-name { font-size: 13px; font-weight: 600; }
.acc-uuid { margin-top: 6px; word-break: break-all; font-size: 10.5px; line-height: 1.45; }
.acc-add { width: 100%; justify-content: center; height: 34px; font-size: 12.5px; }
.rail-acc-list { display: flex; flex-direction: column; gap: 2px; }
.rail-acc-row {
  display: flex; align-items: center; gap: 8px; width: 100%; padding: 6px 7px; border: none; border-radius: 8px;
  background: transparent; color: var(--text-2); font-size: 12.5px; cursor: pointer; text-align: left;
  transition: background var(--dur) var(--ease), color var(--dur) var(--ease);
}
.rail-acc-row:hover { background: var(--surface-3); color: var(--text); }
.rail-acc-row.on { background: var(--accent-soft); color: var(--accent-text); font-weight: 600; }
.rail-acc-row .avatar { width: 22px; height: 22px; font-size: 10.5px; }
.rail-manage { justify-content: flex-start; }
@media (max-width: 1120px) { .account-rail { width: 196px; } }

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
.toast {
  display: inline-flex; align-items: center; gap: 8px; padding: 8px 14px; border-radius: 10px;
  background: var(--surface); border: 1px solid var(--border); box-shadow: var(--shadow-2);
  font-size: 12.5px; color: var(--text); max-width: 620px;
}
.toast.ok { color: var(--ok); }
.toast.warn { color: var(--warn); }
.toast.error { color: var(--danger); }
.toast-enter-active { animation: toast-in var(--dur) var(--ease-out); }
.toast-leave-active { transition: opacity var(--dur-fast) var(--ease); }
.toast-leave-to { opacity: 0; }

/* ---------- 账号弹窗内容 ---------- */
.acc-list { display: flex; flex-direction: column; gap: 4px; }
.acc-row { display: flex; align-items: center; gap: 10px; padding: 8px 10px; border-radius: 10px; cursor: pointer; transition: background var(--dur) var(--ease); }
.acc-row:hover { background: var(--surface-2); }
.acc-row.current { background: var(--accent-soft); }
.acc-name { display: flex; align-items: center; gap: 6px; font-weight: 500; }
.acc-section { margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border); }
.code-box { margin-top: 8px; padding: 14px; border-radius: 12px; background: var(--surface-2); border: 1px dashed var(--border-strong); }
.code { font-family: var(--mono); font-size: 24px; letter-spacing: 0.18em; font-weight: 600; color: var(--accent-text); margin-top: 6px; user-select: text; }
.link { color: var(--accent-text); text-decoration: underline; cursor: pointer; user-select: text; }
</style>
