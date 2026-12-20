<template>
  <div class="page link">
    <div class="head">
      <div>
        <div class="page-title">联机</div>
        <div class="page-sub">基于 Terracotta 的局域网联机：创建房间把房间码告诉朋友，或输入朋友的房间码加入</div>
      </div>
      <button class="btn" :disabled="busy" @click="refresh"><Icon name="refresh" :size="14" /> 刷新状态</button>
    </div>

    <div class="card status">
      <div class="status-item"><span class="tiny muted">联机组件</span><span class="chip" :class="st.installed ? 'ok' : ''">{{ st.installed ? '已安装' : '未安装' }}</span></div>
      <div class="status-item"><span class="tiny muted">运行状态</span><span class="chip" :class="st.running ? 'ok' : ''">{{ st.running ? '运行中' : '未启动' }}</span></div>
      <div class="status-item"><span class="tiny muted">游戏名</span><span class="num">{{ st.playerName || '—' }}</span></div>
      <div class="status-item grow"><span class="tiny muted">当前状态</span><span class="ellipsis">{{ st.stateText || '—' }}</span></div>
      <div v-if="st.roomCode" class="code-box"><span class="tiny muted">房间码</span><span class="room-code num">{{ st.roomCode }}</span><button class="btn sm" @click="copy(st.roomCode)"><Icon name="copy" :size="13" /> 复制</button></div>
    </div>

    <div class="grid">
      <div class="card panel">
        <div class="section-title"><Icon name="play" :size="15" /> 启动与创建</div>
        <label class="ctrl" style="margin-top: 10px"><span class="tiny muted">游戏名（显示给同一房间的朋友）</span><input v-model="player" class="input" maxlength="20" placeholder="例如 Steve" /></label>
        <div class="row" style="gap: 8px; margin-top: 10px; flex-wrap: wrap">
          <button v-if="!st.installed" class="btn primary" :disabled="busy" @click="act('install')"><Icon name="download" :size="14" /> 下载联机组件</button>
          <button v-if="!st.installed" class="btn" :disabled="busy" @click="act('import')" title="自动下载太慢或被网络卡住时：手动下载官方发行包（.tar.gz / .zip）后在这里导入"><Icon name="folder" :size="14" /> 导入本地包…</button>
          <button v-if="st.installed" class="btn primary" :disabled="busy || st.running" @click="act('start')"><Icon name="play" :size="14" /> 启动联机组件</button>
          <button v-if="st.running" class="btn ghost" :disabled="busy" @click="act('stop')"><Icon name="stop" :size="13" /> 关闭联机组件</button>
        </div>
        <div class="sep"></div>
        <label class="ctrl"><span class="tiny muted">房间名</span><input v-model="room" class="input" maxlength="30" placeholder="给房间起个名字" /></label>
        <div class="row" style="gap: 8px; margin-top: 10px; flex-wrap: wrap">
          <button class="btn" :disabled="busy || !st.running" @click="act('create')"><Icon name="users" :size="14" /> 创建房间</button>
          <button class="btn ghost" :disabled="busy || !st.running" @click="act('leave')"><Icon name="x" :size="13" /> 离开房间</button>
        </div>
      </div>

      <div class="card panel">
        <div class="section-title"><Icon name="link" :size="15" /> 加入房间</div>
        <label class="ctrl" style="margin-top: 10px"><span class="tiny muted">朋友的房间码</span><input v-model="roomCode" class="input mono" maxlength="30" placeholder="输入房间码或邀请码" @keyup.enter="act('join')" /></label>
        <div class="row" style="margin-top: 10px">
          <button class="btn primary" :disabled="busy || !st.running" @click="act('join')"><Icon name="link" :size="14" /> 加入房间</button>
        </div>
        <div class="tiny muted" style="margin-top: 10px; line-height: 1.7">先启动联机组件，再创建或加入房间。同一房间的玩家在游戏里通过「多人游戏 → 局域网」互相看到。自动下载失败（GitHub 镜像太慢 / 被网络拦截）时，可以到项目主页 <span class="mono">github.com/burningtnt/Terracotta</span> 下载与系统匹配的发行包，再用左边的「导入本地包…」安装。</div>
      </div>
    </div>

    <div class="card logs">
      <div class="section-title"><Icon name="terminal" :size="15" /> 日志</div>
      <pre class="log-box">{{ logText || '（暂无日志）' }}</pre>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { toast } from '../store';

const st = ref<any>({ installed: false, running: false, playerName: '', stateText: '', roomCode: '', logs: [] });
const player = ref('');
const room = ref('');
const roomCode = ref('');
const busy = ref(false);
const extraLogs = ref<string[]>([]);
let timer = 0;

const logText = computed(() => {
  const all = [...(st.value.logs || []), ...extraLogs.value];
  return all.slice(-120).join('\n');
});

async function refresh() {
  try {
    const res = await invoke<any>('link.status');
    if (res?.ok) { st.value = res; if (!player.value && res.playerName) player.value = res.playerName; }
  } catch { /* ignore */ }
}
function appendLogs(lines: string[]) { if (lines?.length) { extraLogs.value = [...extraLogs.value, ...lines].slice(-200); } }
async function copy(t: string) { try { await navigator.clipboard.writeText(t); toast('已复制房间码', 'ok'); } catch { toast('复制失败', 'warn'); } }

async function act(action: string) {
  if (busy.value) return;
  busy.value = true;
  try {
    // 下载 / 导入 / 启动联机组件可能需要几分钟：不要用默认的 120 秒超时把它截断
    const res = await invoke<any>('link.action', { action, player: player.value, room: room.value, code: roomCode.value }, 900000);
    appendLogs(res?.logs || []);
    if (res?.ok) { if (res.message) toast(res.message, 'ok'); }
    else toast(res?.error || '操作失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; await refresh(); }
}

onMounted(() => { refresh(); timer = window.setInterval(refresh, 3000); });
onUnmounted(() => window.clearInterval(timer));
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.status { display: flex; align-items: center; gap: 20px; padding: 12px 16px; flex-wrap: wrap; margin-bottom: 12px; }
.status-item { display: flex; align-items: center; gap: 8px; font-size: 12.5px; }
.code-box { display: flex; align-items: center; gap: 8px; padding: 4px 10px; border-radius: 10px; background: var(--accent-soft); }
.room-code { font-size: 16px; font-weight: 700; letter-spacing: 0.08em; color: var(--accent-text); user-select: text; }
.grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(300px, 1fr)); gap: 12px; }
.panel { padding: 14px 16px; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.sep { height: 1px; background: var(--border); margin: 14px 0; }
.mono { font-family: var(--mono); }
.logs { margin-top: 12px; padding: 14px 16px; }
.log-box { margin: 8px 0 0; padding: 10px 12px; border-radius: 9px; background: var(--surface-2); border: 1px solid var(--border); max-height: 230px; overflow: auto; font-family: var(--mono); font-size: 11.5px; line-height: 1.55; white-space: pre-wrap; word-break: break-all; color: var(--text-2); }
</style>
