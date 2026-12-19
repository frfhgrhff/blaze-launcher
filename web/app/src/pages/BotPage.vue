<template>
  <div class="page bot">
    <div class="head">
      <div>
        <div class="page-title">假人 BOT</div>
        <div class="page-sub">通过 RCON 连接本地服务端（需安装 Carpet 及 RCON 已开启），用 Carpet 的 /player 指令生成与控制假人</div>
      </div>
      <span class="chip" :class="st.connected ? 'ok' : ''">{{ st.connected ? ('已连接 ' + st.host + ':' + st.port) : '未连接' }}</span>
    </div>

    <div class="grid">
      <div class="card panel">
        <div class="section-title"><Icon name="server" :size="15" /> 服务端连接（RCON）</div>
        <div class="row wrap" style="align-items: flex-end; gap: 10px; margin-top: 10px">
          <label class="ctrl"><span class="tiny muted">主机</span><input v-model="host" class="input" style="width: 140px" /></label>
          <label class="ctrl"><span class="tiny muted">端口</span><input v-model.number="port" class="input num" style="width: 90px" /></label>
          <label class="ctrl grow" style="min-width: 120px"><span class="tiny muted">RCON 密码</span><input v-model="password" type="password" class="input" placeholder="server.properties 里的 rcon.password" /></label>
        </div>
        <div class="row" style="gap: 8px; margin-top: 10px">
          <button class="btn primary" :disabled="busy" @click="connect"><Icon name="link" :size="14" /> 连接</button>
          <button class="btn" :disabled="busy || !st.connected" @click="disconnect"><Icon name="x" :size="14" /> 断开</button>
        </div>
        <div class="tiny muted" style="margin-top: 10px; line-height: 1.7">服务器需要在 server.properties 里设置 <span class="mono">enable-rcon=true</span>、<span class="mono">rcon.password</span>，并安装 Carpet 模组。假人是用 Carpet 的 <span class="mono">/player</span> 指令实现的，不是外挂客户端。</div>
      </div>

      <div class="card panel">
        <div class="section-title"><Icon name="users" :size="15" /> 生成假人</div>
        <label class="ctrl" style="margin-top: 10px"><span class="tiny muted">假人名字（游戏内玩家名）</span><input v-model="botName" class="input" maxlength="16" placeholder="例如 bot1" /></label>
        <div class="row wrap" style="gap: 8px; margin-top: 10px">
          <button class="btn primary" :disabled="busy || !st.connected" @click="spawn"><Icon name="plus" :size="14" /> 生成假人</button>
          <button class="btn" :disabled="busy || !st.connected" @click="despawn"><Icon name="trash" :size="14" /> 踢出假人</button>
          <button class="btn ghost" :disabled="busy || !st.connected" @click="run('list')">查看在线</button>
        </div>
        <div class="sep"></div>
        <div class="row" style="gap: 8px">
          <input v-model="custom" class="input grow mono" placeholder="自定义指令，例如 player bot1 attack continuous" @keyup.enter="sendCustom" />
          <button class="btn" :disabled="busy || !st.connected" @click="sendCustom">发送</button>
        </div>
        <div class="tiny muted" style="margin-top: 8px">常用：<span class="mono">player 名字 spawn</span> · <span class="mono">player 名字 remove</span> · <span class="mono">player 名字 attack continuous</span>（持续攻击）· <span class="mono">player 名字 stop</span></div>
      </div>
    </div>

    <div class="card logs">
      <div class="section-title"><Icon name="terminal" :size="15" /> 指令日志</div>
      <pre class="log-box">{{ logText || '（暂无日志）' }}</pre>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { toast } from '../store';

const host = ref('127.0.0.1');
const port = ref(25575);
const password = ref('');
const botName = ref('bot1');
const custom = ref('');
const busy = ref(false);
const st = ref<any>({ connected: false, host: '', port: 0, logs: [] });
let poll = 0;

const logText = computed(() => (st.value.logs || []).slice(-80).join('\n'));

function apply(res: any) { if (res) st.value = res; }
async function refresh() { try { apply(await invoke<any>('bot.status')); } catch { /* ignore */ } }

async function connect() {
  if (busy.value) return; busy.value = true;
  try {
    const res = await invoke<any>('bot.connect', { host: host.value, port: port.value, password: password.value });
    apply(res);
    if (res?.ok) toast('已连接 RCON', 'ok'); else toast(res?.error || '连接失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; }
}
async function disconnect() {
  busy.value = true;
  try { apply(await invoke<any>('bot.disconnect')); } catch { /* ignore */ }
  finally { busy.value = false; }
}
async function run(cmd: string) {
  if (busy.value) return; busy.value = true;
  try {
    const res = await invoke<any>('bot.command', { command: cmd });
    apply(res);
    if (!res?.ok) toast(res?.error || '执行失败', 'error', 4000);
  } catch (e: any) { toast(e.message, 'error'); }
  finally { busy.value = false; }
}
async function spawn() {
  const n = botName.value.trim();
  if (!/^[A-Za-z0-9_]{1,16}$/.test(n)) { toast('假人名字只能是 1~16 位字母、数字或下划线', 'info'); return; }
  await run(`player ${n} spawn`);
}
async function despawn() {
  const n = botName.value.trim(); if (!n) return;
  await run(`player ${n} remove`);
}
async function sendCustom() { const c = custom.value.trim(); if (c) { await run(c); custom.value = ''; } }

onMounted(() => { refresh(); poll = window.setInterval(refresh, 2500); });
onUnmounted(() => window.clearInterval(poll));
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 12px; }
.panel { padding: 14px 16px; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.sep { height: 1px; background: var(--border); margin: 14px 0; }
.mono { font-family: var(--mono); font-size: 12px; }
.logs { margin-top: 12px; padding: 14px 16px; }
.log-box { margin: 8px 0 0; padding: 10px 12px; border-radius: 9px; background: var(--surface-2); border: 1px solid var(--border); height: 200px; overflow: auto; font-family: var(--mono); font-size: 11.5px; line-height: 1.55; white-space: pre-wrap; word-break: break-all; color: var(--text-2); }
</style>
