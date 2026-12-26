<template>
  <div class="page link">
    <div class="head">
      <div>
        <div class="page-title">联机</div>
        <div class="page-sub">Terracotta（陶瓦）局域网联机：先安装并启动组件，然后创建房间或加入房间</div>
      </div>
      <button class="btn" :disabled="busy" @click="refresh"><Icon name="refresh" :size="14" :class="{ spin: busy }" /> 刷新状态</button>
    </div>

    <div class="card status-bar">
      <span class="chip" :class="st.installed ? 'ok' : ''">组件 {{ st.installed ? '已安装' : '未安装' }}</span>
      <span class="chip" :class="st.running ? 'ok' : ''">{{ st.running ? '运行中' : '未启动' }}</span>
      <span class="tiny muted ellipsis grow">{{ st.stateText || (st.installed ? '待机中' : '先安装陶瓦联机组件') }}</span>
      <span v-if="st.roomCode" class="code-box"><span class="tiny muted">房间码</span><b class="room-code num">{{ st.roomCode }}</b><button class="btn sm" @click="copy(st.roomCode)"><Icon name="copy" :size="13" /> 复制</button></span>
    </div>

    <div v-if="!st.installed" class="card install-panel">
      <div class="section-title"><Icon name="download" :size="15" /> 安装陶瓦联机组件</div>
      <div class="tiny muted" style="margin: 8px 0 12px; line-height: 1.75">从官方发行包安装 Terracotta v0.4.2（只装到启动器数据目录，不写系统目录）。网络下载失败时可以手动到 github.com/burningtnt/Terracotta 下载对应系统的发行包，再用「导入本地包…」安装。</div>
      <div class="row wrap" style="gap: 8px">
        <button class="btn primary lg" :disabled="busy" @click="act('install')"><Icon :name="busy ? 'refresh' : 'download'" :size="15" :class="{ spin: busy }" /> {{ busy ? '正在安装…' : '安装陶瓦' }}</button>
        <button class="btn" :disabled="busy" @click="act('import')"><Icon name="folder" :size="14" /> 导入本地包…</button>
      </div>
    </div>

    <template v-else>
      <div class="card start-panel">
        <div class="row wrap" style="gap: 10px; align-items: center">
          <label class="ctrl"><span class="tiny muted">游戏名（显示给同一房间的朋友）</span><input v-model="player" class="input" maxlength="20" placeholder="例如 Steve" /></label>
          <button v-if="!st.running" class="btn primary" :disabled="busy || !player.trim()" @click="act('start')"><Icon name="play" :size="14" /> 启动陶瓦</button>
          <button v-else class="btn ghost" :disabled="busy" @click="act('stop')"><Icon name="stop" :size="13" /> 关闭陶瓦</button>
        </div>
        <div class="tiny muted" style="margin-top: 8px; line-height: 1.65">创建 / 加入房间前，请先在 Minecraft 里打开一个世界并「对局域网开放」——陶瓦会扫描本机游戏端口。</div>
      </div>

      <div class="options">
        <div class="card option-card">
          <div class="option-icon"><Icon name="users" :size="22" /></div>
          <div class="option-title">创建房间</div>
          <div class="tiny muted option-desc">把房间码告诉朋友，他们输入房间码就能加入。</div>
          <input v-model="room" class="input" maxlength="30" placeholder="房间名，例如 生存小分队" @keyup.enter="act('create')" />
          <button class="btn primary lg" :disabled="busy || !st.running || !room.trim()" @click="act('create')"><Icon name="plus" :size="15" /> 创建房间</button>
        </div>
        <div class="card option-card">
          <div class="option-icon"><Icon name="link" :size="22" /></div>
          <div class="option-title">加入房间</div>
          <div class="tiny muted option-desc">输入朋友分享的 6 位房间码或邀请码，直接进入他们的房间。</div>
          <input v-model="roomCode" class="input mono" maxlength="30" placeholder="房间码 / 邀请码" @keyup.enter="act('join')" />
          <button class="btn primary lg" :disabled="busy || !st.running || !roomCode.trim()" @click="act('join')"><Icon name="link" :size="15" /> 加入房间</button>
        </div>
      </div>
      <div v-if="st.roomCode || extraLogs.length" class="row wrap" style="margin-top: 10px; gap: 8px">
        <button v-if="st.roomCode" class="btn sm ghost" :disabled="busy" @click="act('leave')"><Icon name="x" :size="13" /> 离开房间</button>
        <button v-if="extraLogs.length" class="btn sm ghost" @click="extraLogs = []">清除提示</button>
        <span class="tiny muted">{{ lastHint }}</span>
      </div>
    </template>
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
const lastHint = computed(() => extraLogs.value.slice(-1)[0] || '');

async function refresh() {
  try {
    const res = await invoke<any>('link.status');
    if (res?.ok) { st.value = res; if (!player.value && res.playerName) player.value = res.playerName; }
  } catch { /* ignore */ }
}
async function copy(t: string) { try { await navigator.clipboard.writeText(t); toast('已复制房间码', 'ok'); } catch { toast('复制失败', 'warn'); } }

async function act(action: string) {
  if (busy.value) return;
  busy.value = true;
  try {
    // 下载 / 导入 / 启动可能耗时较长：给足 15 分钟，不要被默认 120 秒超时截断
    const res = await invoke<any>('link.action', { action, player: player.value, room: room.value, code: roomCode.value }, 900000);
    const logs = res?.logs || [];
    if (logs.length) extraLogs.value = [...extraLogs.value, ...logs].slice(-5);
    if (res?.ok) { if (res.message) toast(res.message, 'ok'); if (action === 'create') room.value = ''; if (action === 'join') roomCode.value = ''; }
    else toast(res?.error || '操作失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; await refresh(); }
}

onMounted(() => { refresh(); timer = window.setInterval(refresh, 3000); });
onUnmounted(() => window.clearInterval(timer));
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.status-bar { display: flex; align-items: center; gap: 10px; padding: 12px 16px; flex-wrap: wrap; margin-bottom: 14px; }
.code-box { display: inline-flex; align-items: center; gap: 8px; padding: 4px 10px; border-radius: 10px; background: var(--accent-soft); }
.room-code { font-size: 16px; font-weight: 700; letter-spacing: 0.08em; color: var(--accent-text); user-select: text; }
.install-panel, .start-panel { padding: 18px 20px; margin-bottom: 14px; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.options { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px; }
@media (max-width: 900px) { .options { grid-template-columns: 1fr; } }
.option-card { padding: 22px 22px 20px; display: flex; flex-direction: column; align-items: center; text-align: center; gap: 10px; border-radius: 18px; }
.option-icon { width: 52px; height: 52px; border-radius: 16px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; }
.option-title { font-size: 18px; font-weight: 700; }
.option-desc { line-height: 1.7; max-width: 360px; min-height: 40px; }
.option-card .input { width: 100%; max-width: 360px; text-align: center; height: 38px; }
.mono { font-family: var(--mono); }
</style>
