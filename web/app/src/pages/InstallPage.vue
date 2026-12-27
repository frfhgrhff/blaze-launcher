<template>
  <div class="page install">
    <div class="head">
      <div>
        <div class="page-title">安装版本</div>
        <div class="page-sub">下载一个新版本，或者把已有的版本导入进来</div>
      </div>
    </div>

    <!-- 两个入口 -->
    <div class="entries">
      <div class="card entry" :class="{ active: mode === 'new' }" @click="mode = 'new'">
        <div class="entry-icon accent"><Icon name="download" :size="22" /></div>
        <div class="entry-title">安装新版本</div>
        <div class="entry-desc">从 Mojang 官方源下载任意版本，可选 Fabric / Forge / NeoForge / Quilt 加载器。</div>
      </div>
      <div class="card entry" @click="importVersion">
        <div class="entry-icon"><Icon name="folder" :size="22" /></div>
        <div class="entry-title">导入已有版本</div>
        <div class="entry-desc">选择 versions 目录、单个版本文件夹，或者 Modrinth 的 .mrpack 整合包。</div>
      </div>
    </div>

    <div v-if="mode === 'new'" class="card form-card">
      <div class="section-title"><Icon name="cube" :size="15" /> 选择游戏版本</div>
      <div class="ver-toolbar">
        <input v-model="verKeyword" class="input grow" placeholder="筛选版本号，例如 1.21 或 26.1" />
        <div class="seg">
          <button class="seg-btn" :class="{ on: verFilter === 'release' }" @click="verFilter = 'release'">正式版</button>
          <button class="seg-btn" :class="{ on: verFilter === 'all' }" @click="verFilter = 'all'">全部</button>
        </div>
      </div>

      <div v-if="catalogLoading" class="ver-list">
        <div v-for="i in 5" :key="i" class="skeleton" style="height: 34px; border-radius: 8px"></div>
      </div>
      <div v-else-if="catalogError" class="empty">
        <div class="empty-title">版本清单加载失败</div>
        <div class="tiny">{{ catalogError }}</div>
        <button class="btn sm" @click="loadCatalog">重试</button>
      </div>
      <div v-else class="ver-list">
        <button v-for="v in filteredVersions" :key="v.id" class="ver-row" :class="{ on: selected === v.id }" @click="selected = v.id">
          <img class="ver-block-ico" :src="versionIcon(v.id, v.type).src" :title="versionIcon(v.id, v.type).label" :alt="versionIcon(v.id, v.type).label" draggable="false" />
          <span class="ver-id num">{{ v.id }}</span>
          <span class="chip" :class="versionKind(v.id, v.type) === 'release' ? 'ok' : versionKind(v.id, v.type) === 'april' ? 'accent' : ''">{{ versionChipText(v) }}</span>
          <span class="tiny muted grow" style="text-align: right">{{ fmtDate(v.releaseTime) }}</span>
        </button>
      </div>

      <div class="section-title" style="margin-top: 16px"><Icon name="cpu" :size="15" /> 加载器</div>
      <div class="row wrap" style="margin-top: 8px">
        <button v-for="l in loaders" :key="l.key" class="loader-chip" :class="{ on: loader === l.key }" :title="l.label" @click="loader = l.key">
          <img :src="loaderImg(l.key)" class="loader-ico" alt="" draggable="false" /> {{ l.label }}
        </button>
      </div>

      <div class="section-title" style="margin-top: 16px"><Icon name="flag" :size="15" /> 实例名</div>
      <div class="row" style="margin-top: 8px">
        <input v-model="name" class="input grow" placeholder="留空则自动命名" />
      </div>

      <div class="install-foot">
        <div class="tiny muted grow">
          <template v-if="selected">将安装 <b>{{ selected }}</b><template v-if="loader !== 'vanilla'"> · {{ loaderLabel(loader) }}</template></template>
          <template v-else>先选一个版本</template>
        </div>
        <button class="btn primary lg" :disabled="!selected || installing" @click="runInstall">
          <Icon :name="installing ? 'refresh' : 'download'" :size="16" :class="{ spin: installing }" />
          {{ installing ? '正在安装…' : '开始安装' }}
        </button>
      </div>
    </div>

    <!-- 安装日志 -->
    <div v-if="logLines.length || installing" class="card log-card">
      <div class="row" style="justify-content: space-between; margin-bottom: 8px">
        <div class="section-title"><Icon name="terminal" :size="15" /> 安装日志</div>
        <span class="chip" :class="installState === 'done' ? 'ok' : installState === 'error' ? 'danger' : 'accent'">
          {{ installState === 'done' ? '已完成' : installState === 'error' ? '失败' : '进行中' }}
        </span>
      </div>
      <div ref="logEl" class="log num">
        <div v-for="(line, i) in logLines" :key="i" class="log-line">{{ line }}</div>
      </div>
      <div v-if="installState === 'done' && doneName" class="row" style="margin-top: 10px">
        <button class="btn primary" @click="openDone"><Icon name="play" :size="14" /> 查看实例</button>
        <span class="tiny muted">「{{ doneName }}」已添加到实例库</span>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke, onEvent } from '../bridge';
import { state, navigate, toast } from '../store';
import { versionIcon, versionKind } from '../versionIcons';

const mode = ref<'new' | 'browse'>('new');
const catalog = ref<any>(null);
const catalogLoading = ref(true);
const catalogError = ref('');
const verKeyword = ref('');
const verFilter = ref<'release' | 'all'>('release');
const selected = ref('');
const loader = ref('vanilla');
const name = ref('');
const installing = ref(false);
const installState = ref<'idle' | 'running' | 'done' | 'error'>('idle');
const logLines = ref<string[]>([]);
const logEl = ref<HTMLElement | null>(null);
const doneName = ref('');

const loaders = [
  { key: 'vanilla', label: '原版' },
  { key: 'fabric', label: 'Fabric' },
  { key: 'quilt', label: 'Quilt' },
  { key: 'forge', label: 'Forge' },
  { key: 'neoforge', label: 'NeoForge' },
];
function loaderLabel(k: string) { return loaders.find((l) => l.key === k)?.label || k; }
function loaderImg(k: string) { return k === 'vanilla' ? '/legacy-icons/icons/ver-vanilla.png' : '/legacy-icons/icons/' + k + '.png'; }
function versionChipText(v: any) {
  const kind = versionKind(v.id, v.type);
  return kind === 'april' ? '愚人节版' : kind === 'snapshot' ? '快照' : kind === 'old' ? '远古版' : '正式版';
}

const filteredVersions = computed(() => {
  const all = catalog.value?.versions || [];
  const k = verKeyword.value.trim().toLowerCase();
  return all.filter((v: any) =>
    (verFilter.value === 'all' || v.type === 'release') &&
    (!k || v.id.toLowerCase().includes(k))).slice(0, 80);
});

function fmtDate(s: string | null) {
  if (!s) return '';
  const d = new Date(s);
  return isNaN(d.getTime()) ? '' : d.toLocaleDateString('zh-CN');
}

async function loadCatalog() {
  catalogLoading.value = true; catalogError.value = '';
  try {
    const res = await invoke<any>('install.catalog');
    if (!res.ok) { catalogError.value = res.error || '未知错误'; catalog.value = null; }
    else {
      catalog.value = res;
      if (!selected.value && res.latest?.release) selected.value = res.latest.release;
    }
  } catch (e: any) { catalogError.value = e.message; }
  finally { catalogLoading.value = false; }
}

async function importVersion() {
  try {
    const res = await invoke<any>('install.import');
    if (res?.ok) {
      toast('已导入 ' + (res.displayName || res.name), 'ok');
      if (res.instances) state.info && (state.info.instances = res.instances);
      navigate('instances', res.name);
    } else if (!res?.cancelled) {
      toast(res?.error || '导入失败', 'error', 6000);
    }
  } catch (e: any) { toast(e.message, 'error', 6000); }
}

async function runInstall() {
  if (!selected.value || installing.value) return;
  installing.value = true; installState.value = 'running';
  logLines.value = []; doneName.value = '';
  try {
    const res = await invoke<any>('install.run', { mcVersion: selected.value, loader: loader.value, name: name.value.trim() });
    if (!res.ok) { toast(res.error || '启动安装失败', 'error', 5000); installing.value = false; installState.value = 'error'; }
  } catch (e: any) { toast(e.message, 'error', 5000); installing.value = false; installState.value = 'error'; }
}

function openDone() { if (doneName.value) navigate('instances', doneName.value); }

let offLog: (() => void) | null = null;
let offDone: (() => void) | null = null;
let offStarted: (() => void) | null = null;

onMounted(async () => {
  offLog = onEvent('install.log', (p) => {
    logLines.value.push(p.line);
    if (logLines.value.length > 400) logLines.value.splice(0, logLines.value.length - 400);
    nextTick(() => { if (logEl.value) logEl.value.scrollTop = logEl.value.scrollHeight; });
  });
  offStarted = onEvent('install.started', (p) => {
    // 在别处启动了安装（或者离开本页再回来）：同步状态，避免重复点击或被提示「已有安装在进行」
    if (!installing.value) { installing.value = true; installState.value = 'running'; logLines.value = []; doneName.value = ''; }
    if (p?.name && !name.value.trim()) name.value = p.name;
  });
  offDone = onEvent('install.done', (p) => {
    installing.value = false;
    installState.value = p.ok ? 'done' : 'error';
    if (p.ok) {
      doneName.value = p.name;
      if (p.instances && state.info) state.info.instances = p.instances;
      toast('安装完成：' + p.name, 'ok');
    } else {
      logLines.value.push('✗ ' + (p.error || '安装失败'));
      toast('安装失败：' + (p.error || ''), 'error', 6000);
    }
  });
  await loadCatalog();
});
onUnmounted(() => { offLog?.(); offDone?.(); offStarted?.(); });
</script>

<style scoped>
.head { margin-bottom: 16px; }
.entries { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 14px; margin-bottom: 18px; }
.entry { padding: 18px 20px; cursor: pointer; transition: box-shadow var(--dur) var(--ease), border-color var(--dur) var(--ease), transform var(--dur-fast) var(--ease); display: flex; flex-direction: column; gap: 4px; }
.entry:hover { box-shadow: var(--shadow-2); border-color: var(--border-strong); }
.entry:active { transform: scale(0.995); }
.entry.active { border-color: color-mix(in srgb, var(--accent) 45%, var(--border)); }
.entry-icon { width: 42px; height: 42px; border-radius: 12px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; margin-bottom: 8px; }
.entry-icon.accent { background: var(--accent-soft); color: var(--accent-text); }
.entry-title { font-size: 15px; font-weight: 600; }
.entry-desc { font-size: 12px; color: var(--text-3); line-height: 1.65; }
.form-card { padding: 18px 20px; }
.ver-toolbar { display: flex; gap: 8px; margin: 10px 0; }
.seg { display: inline-flex; background: var(--surface-3); border-radius: 9px; padding: 2px; }
.seg-btn { border: none; background: transparent; color: var(--text-2); padding: 0 12px; height: 28px; border-radius: 7px; cursor: pointer; font-size: 12px; font-weight: 500; transition: background var(--dur) var(--ease), color var(--dur) var(--ease); }
.seg-btn.on { background: var(--surface); color: var(--text); box-shadow: var(--shadow-1); }
.ver-list { display: grid; grid-template-columns: repeat(auto-fill, minmax(210px, 1fr)); gap: 6px; max-height: 250px; overflow-y: auto; padding-right: 4px; }
.ver-row { display: flex; align-items: center; gap: 8px; height: 34px; padding: 0 10px; border-radius: 8px; border: 1px solid transparent; background: var(--surface-2); color: var(--text); cursor: pointer; text-align: left; transition: background var(--dur) var(--ease), border-color var(--dur) var(--ease); }
.ver-row:hover { background: var(--surface-3); }
.ver-row.on { background: var(--accent-soft); border-color: color-mix(in srgb, var(--accent) 40%, transparent); color: var(--accent-text); }
.ver-id { font-size: 12.5px; font-weight: 500; }
.ver-row .chip { height: 20px; font-size: 10.5px; padding: 0 6px; }
.loader-ico { width: 16px; height: 16px; object-fit: contain; vertical-align: -3px; margin-right: 3px; image-rendering: auto; }
.ver-block-ico { width: 22px; height: 22px; object-fit: contain; flex: none; image-rendering: auto; }
.loader-chip {
 height: 34px; padding: 0 16px; border-radius: 9px; border: 1px solid var(--border); background: var(--surface-2); color: var(--text-2); font-size: 12.5px; font-weight: 500; cursor: pointer; transition: all var(--dur) var(--ease); }
.loader-chip:hover { background: var(--surface-3); }
.loader-chip:active { transform: scale(0.97); }
.loader-chip.on { background: var(--accent); border-color: transparent; color: var(--text-invert); }
.install-foot { display: flex; align-items: center; gap: 12px; margin-top: 18px; padding-top: 14px; border-top: 1px solid var(--border); }
.log-card { margin-top: 14px; padding: 16px 18px; }
.log { max-height: 220px; overflow-y: auto; background: var(--surface-2); border-radius: 10px; padding: 10px 12px; font-size: 11.5px; line-height: 1.65; color: var(--text-2); user-select: text; }
.log-line { white-space: pre-wrap; word-break: break-all; }
</style>
