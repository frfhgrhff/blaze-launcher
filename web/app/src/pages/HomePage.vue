<template>
  <div class="page home">
    <div class="hello">
      <div>
        <div class="page-title">{{ greeting }}</div>
        <div class="page-sub">{{ subtitle }}</div>
      </div>
      <div class="row">
        <button v-if="state.info?.running" class="btn danger" @click="stopGame">
          <Icon name="stop" :size="15" /> 结束游戏
        </button>
        <button v-else-if="ov?.selectedInstance" class="btn primary lg" :disabled="busy" @click="launch(ov.selectedInstance, '', '')">
          <Icon name="play" :size="15" /> 启动 {{ displayName(ov.selectedInstance) }}
        </button>
      </div>
    </div>

    <div v-if="loading" class="home-skeleton">
      <div class="skeleton" style="height: 92px; border-radius: 14px"></div>
      <div class="skeleton" style="height: 150px; border-radius: 14px"></div>
      <div class="skeleton" style="height: 150px; border-radius: 14px"></div>
    </div>

    <template v-else-if="ov">
      <section class="card hero">
        <div class="hero-left">
          <div class="tiny muted">当前实例</div>
          <div class="hero-name">{{ displayName(ov.selectedInstance) || '还没有实例' }}</div>
          <div v-if="ov.selectedInstance" class="row wrap" style="margin-top: 8px">
            <span class="chip accent">{{ ov.selectedInstance.versionId }}</span>
            <span v-for="l in ov.selectedInstance.loaders || []" :key="l" class="chip">{{ l }}</span>
            <span v-if="ov.selectedInstance.running" class="chip ok">运行中</span>
          </div>
          <div v-else class="page-sub" style="margin-top: 6px">去「安装版本」装一个，或从已有目录导入。</div>
        </div>
        <div class="hero-right">
          <div class="stat"><div class="stat-num num">{{ ov.instances.length }}</div><div class="tiny muted">实例</div></div>
          <div class="stat"><div class="stat-num num">{{ ov.worlds.length }}</div><div class="tiny muted">存档</div></div>
          <div class="stat"><div class="stat-num num">{{ (ov.servers?.length || 0) + (ov.localServers?.length || 0) }}</div><div class="tiny muted">服务器</div></div>
        </div>
      </section>

      <section class="block">
        <div class="row block-head">
          <div class="section-title"><Icon name="globe" :size="16" /> 存档</div>
          <span class="tiny muted">{{ displayName(ov.selectedInstance) || '' }} 的世界</span>
        </div>
        <div v-if="ov.worlds.length" class="tile-grid">
          <div v-for="w in ov.worlds" :key="w.folder" class="card tile world-tile">
            <div class="tile-top">
              <div class="tile-icon world"><Icon name="globe" :size="20" /></div>
              <div class="grow">
                <div class="tile-title ellipsis">{{ w.name }}</div>
                <div class="tiny muted ellipsis">{{ w.version || '' }} · {{ w.gameMode || '' }} · {{ fmtTime(w.lastPlayed) }}</div>
              </div>
            </div>
            <div class="tile-meta">
              <span class="chip">种子 {{ w.seed }}</span>
              <span class="tiny muted">{{ fmtBytes(w.sizeBytes) }}</span>
            </div>
            <div class="tile-actions">
              <button class="btn sm primary" :disabled="busy || state.info?.running" @click="launch(ov.selectedInstance, w.folder, '')">
                <Icon name="play" :size="13" /> 直进存档
              </button>
              <button class="btn sm" @click="copy(String(w.seed))"><Icon name="copy" :size="13" /> 复制种子</button>
            </div>
          </div>
        </div>
        <div v-else class="empty card">
          <div class="empty-icon"><Icon name="globe" :size="20" /></div>
          <div class="empty-title">还没有存档</div>
          <div class="tiny">启动一次游戏并创建世界后，存档会出现在这里，可以直接一键进入。</div>
        </div>
      </section>

      <section class="block">
        <div class="row block-head">
          <div class="section-title"><Icon name="server" :size="16" /> 服务器</div>
          <span class="tiny muted">来自该实例的 servers.dat 与本地服务器列表（不只是本启动器开的）</span>
        </div>
        <div v-if="allServers.length" class="tile-grid">
          <div v-for="s in allServers" :key="s.key" class="card tile">
            <div class="tile-top">
              <div class="tile-icon server"><Icon :name="s.kind === 'local' ? 'server' : 'link'" :size="20" /></div>
              <div class="grow">
                <div class="tile-title ellipsis">{{ s.name }}</div>
                <div class="tiny muted ellipsis">{{ s.address }}</div>
              </div>
              <span v-if="s.running" class="chip ok">运行中</span>
            </div>
            <div class="tile-actions">
              <button v-if="s.kind === 'saved'" class="btn sm primary" :disabled="busy || state.info?.running" @click="launch(ov.selectedInstance, '', s.address)">
                <Icon name="play" :size="13" /> 直进服务器
              </button>
              <span v-else class="tiny muted">本地服务器 · 在「更多 → 服务器」管理</span>
            </div>
          </div>
        </div>
        <div v-else class="empty card">
          <div class="empty-icon"><Icon name="server" :size="20" /></div>
          <div class="empty-title">还没有服务器</div>
          <div class="tiny">在游戏里添加过的服务器会从 servers.dat 读出来，显示在这里。</div>
        </div>
      </section>

      <section class="block">
        <div class="row block-head">
          <div class="section-title"><Icon name="library" :size="16" /> 最近实例</div>
          <button class="btn sm ghost" @click="navigate('instances')">全部实例 <Icon name="chevron-right" :size="13" /></button>
        </div>
        <div v-if="ov.instances.length" class="recent-list">
          <div v-for="i in ov.instances" :key="i.name" class="recent-row card" @click="openInstance(i.name)">
            <div class="tile-icon"><Icon name="cube" :size="18" /></div>
            <div class="grow">
              <div class="tile-title ellipsis">{{ i.displayName || i.name }}</div>
              <div class="tiny muted">{{ i.versionId }}<template v-if="i.loaders?.length"> · {{ i.loaders.join(' / ') }}</template></div>
            </div>
            <span v-if="i.running" class="chip ok">运行中</span>
            <Icon name="chevron-right" :size="16" class="muted" />
          </div>
        </div>
      </section>
    </template>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, navigate, toast, fmtBytes, fmtTime } from '../store';

const ov = ref<any>(null);
const loading = ref(true);
const busy = ref(false);

const greeting = computed(() => {
  const h = new Date().getHours();
  if (h < 5) return '夜深了';
  if (h < 11) return '早上好';
  if (h < 13) return '中午好';
  if (h < 18) return '下午好';
  return '晚上好';
});
const subtitle = computed(() => '今天想玩点什么？');

const allServers = computed(() => {
  const o = ov.value;
  if (!o) return [];
  const list: any[] = [];
  for (const s of o.servers || []) list.push({ key: 'saved:' + s.ip + s.name, kind: 'saved', name: s.name, address: s.ip });
  for (const s of o.localServers || []) list.push({ key: 'local:' + s.dir, kind: 'local', name: `${s.type} ${s.mcVersion}`, address: `${s.dir}`, running: s.running });
  return list;
});

function displayName(i: any) { return i ? (i.displayName || i.name) : ''; }
function openInstance(name: string) { navigate('instances', name); }

async function load() {
  loading.value = true;
  try { ov.value = await invoke('home.overview'); }
  catch (e: any) { toast(e.message, 'error'); }
  finally { loading.value = false; }
}

async function launch(instance: any, world: string, server: string) {
  if (!instance || busy.value) return;
  busy.value = true;
  try {
    const res = await invoke<any>('instances.launch', { name: instance.name, world, server });
    if (res.ok) { toast('已启动 ' + (instance.displayName || instance.name), 'ok'); state.info && (state.info.running = true); }
    else toast(res.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; }
}

async function stopGame() {
  try { await invoke('instances.stop'); state.info && (state.info.running = false); toast('已请求结束游戏', 'info'); }
  catch (e: any) { toast(e.message, 'error'); }
}

async function copy(text: string) {
  try { await navigator.clipboard.writeText(text); toast('已复制：' + text, 'ok'); } catch { toast('复制失败', 'warn'); }
}

onMounted(load);
</script>

<style scoped>
.home { display: flex; flex-direction: column; gap: 18px; }
.hello { display: flex; align-items: center; justify-content: space-between; gap: 16px; }
.home-skeleton { display: flex; flex-direction: column; gap: 16px; }
.hero { display: flex; align-items: center; justify-content: space-between; padding: 20px 24px; gap: 20px; }
.hero-name { font-size: 20px; font-weight: 600; margin-top: 2px; }
.hero-right { display: flex; gap: 26px; }
.stat { text-align: center; min-width: 54px; }
.stat-num { font-size: 21px; font-weight: 600; }
.block-head { justify-content: space-between; margin-bottom: 8px; }
.tile-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(260px, 1fr)); gap: 12px; }
.tile { padding: 14px; display: flex; flex-direction: column; gap: 10px; transition: transform var(--dur) var(--ease), box-shadow var(--dur) var(--ease); }
.tile:hover { box-shadow: var(--shadow-2); }
.tile-top { display: flex; align-items: center; gap: 10px; }
.tile-icon { width: 38px; height: 38px; border-radius: 11px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; flex: none; }
.tile-icon.world { background: var(--ok-soft); color: var(--ok); }
.tile-icon.server { background: var(--accent-soft); color: var(--accent-text); }
.tile-title { font-size: 13.5px; font-weight: 600; }
.tile-meta { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.tile-actions { display: flex; gap: 8px; align-items: center; }
.recent-list { display: flex; flex-direction: column; gap: 6px; }
.recent-row { display: flex; align-items: center; gap: 10px; padding: 10px 12px; cursor: pointer; transition: background var(--dur) var(--ease), transform var(--dur-fast) var(--ease); }
.recent-row:hover { background: var(--surface-2); }
.recent-row:active { transform: scale(0.995); }
</style>
