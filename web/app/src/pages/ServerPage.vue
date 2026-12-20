<template>
  <div class="page server">
    <div class="head">
      <div>
        <div class="page-title">服务器</div>
        <div class="page-sub">本地 Minecraft 服务端：新建、启动 / 停止、控制台指令、server.properties 与 RCON 设置。服务端文件放在游戏目录下（实例目录的 server 文件夹）</div>
      </div>
      <button class="btn" :disabled="loading" @click="reload"><Icon name="refresh" :size="14" /> 刷新</button>
    </div>

    <div class="card create-card">
      <div class="section-title"><Icon name="plus" :size="15" /> 新建服务端</div>
      <div class="row wrap" style="align-items: flex-end; gap: 10px; margin-top: 10px">
        <label class="ctrl"><span class="tiny muted">基于实例</span>
          <select v-model="instanceName" class="select" style="width: 190px" @change="onInst">
            <option value="">选择实例</option>
            <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
          </select>
        </label>
        <label class="ctrl"><span class="tiny muted">类型</span>
          <select v-model="type" class="select" style="width: 120px">
            <option value="vanilla">原版</option><option value="paper">Paper</option><option value="purpur">Purpur</option>
            <option value="fabric">Fabric</option><option value="forge">Forge</option><option value="neoforge">NeoForge</option><option value="quilt">Quilt</option>
          </select>
        </label>
        <label class="ctrl"><span class="tiny muted">Minecraft 版本</span><input v-model="mcVersion" class="input num" style="width: 100px" placeholder="1.21.11" /></label>
        <label class="ctrl"><span class="tiny muted">加载器版本</span><input v-model="loaderVersion" class="input num" style="width: 100px" placeholder="latest" title="Fabric / Forge / NeoForge 等加载器版本；留空或 latest 用最新" /></label>
        <label class="ctrl"><span class="tiny muted">内存 (MB)</span><input v-model.number="memoryMb" type="number" class="input num" style="width: 90px" /></label>
        <button class="btn primary" :disabled="creating || !instanceName" @click="create"><Icon name="download" :size="14" /> {{ creating ? '正在下载 / 生成…' : '创建服务端' }}</button>
      </div>
      <div v-if="createLog" class="tiny muted mono" style="margin-top: 8px; white-space: pre-wrap">{{ createLog }}</div>
    </div>

    <div v-if="servers.length" class="list">
      <div v-for="s in servers" :key="s.dir" class="card srv" :class="{ sel: selected === s.dir }">
        <div class="srv-ico"><Icon name="server" :size="19" /></div>
        <div class="grow" style="min-width: 0; cursor: pointer" @click="select(s)">
          <div class="row" style="gap: 8px; flex-wrap: wrap">
            <span class="srv-name">{{ s.instance }} · {{ s.type }} {{ s.mcVersion }}</span>
            <span class="chip" :class="s.running ? 'ok' : ''">{{ s.running ? '运行中' : '已停止' }}</span>
            <span class="chip">端口 {{ s.port }}</span>
            <span v-if="!s.eula" class="chip warn">未同意 EULA</span>
          </div>
          <div class="tiny muted mono ellipsis" style="margin-top: 3px" :title="s.dir">{{ s.dir }}</div>
        </div>
        <div class="row" style="gap: 6px; flex-wrap: wrap; justify-content: flex-end">
          <button v-if="!s.eula" class="btn sm" @click="act(s, 'eula', { accept: true })">同意 EULA</button>
          <button v-if="!s.running" class="btn sm primary" @click="act(s, 'start')"><Icon name="play" :size="13" /> 启动</button>
          <button v-if="s.running" class="btn sm" @click="act(s, 'stop')"><Icon name="stop" :size="13" /> 停止</button>
          <button v-if="s.running" class="btn sm ghost" @click="act(s, 'kill')">强制结束</button>
          <button class="btn sm ghost" @click="remove(s)"><Icon name="trash" :size="13" /></button>
        </div>
      </div>
    </div>
    <div v-else-if="!loading" class="empty card">
      <div class="empty-icon"><Icon name="server" :size="20" /></div>
      <div class="empty-title">还没有服务端</div>
      <div class="tiny">选一个实例和类型新建；已有的服务端目录启动时会自动发现。</div>
    </div>

    <div v-if="selected" class="card console">
      <div class="row" style="gap: 8px; margin-bottom: 8px">
        <div class="section-title grow"><Icon name="terminal" :size="15" /> 控制台 · {{ selectedName }}</div>
        <button class="btn sm ghost" @click="refreshConsole"><Icon name="refresh" :size="13" /> 刷新输出</button>
      </div>
      <pre class="console-box">{{ consoleText || '（暂无输出）' }}</pre>
      <div class="row" style="margin-top: 8px; gap: 8px">
        <input v-model="command" class="input grow mono" placeholder="输入服务端指令，例如 list / say hello" @keyup.enter="sendCommand" />
        <button class="btn primary" @click="sendCommand"><Icon name="arrowRight" :size="14" /> 发送</button>
      </div>
    </div>

    <div v-if="selected" class="card props-card">
      <div class="row" style="gap: 8px; margin-bottom: 8px">
        <div class="section-title grow"><Icon name="sliders" :size="15" /> server.properties · {{ selectedName }}</div>
        <span v-if="propsDirty" class="chip warn">未保存</span>
        <button class="btn sm ghost" @click="loadProps"><Icon name="refresh" :size="13" /> 重新读取</button>
        <button class="btn sm primary" :disabled="!propsLoaded || propsSaving || isSelectedRunning" @click="saveProps"><Icon :name="propsSaving ? 'refresh' : 'check'" :size="13" :class="{ spin: propsSaving }" /> 保存配置</button>
      </div>
      <div class="tiny muted" style="margin-bottom: 8px">服务器配置文件的原始文本（保留注释与顺序）。改动在下次启动服务端时生效；服务端运行中不能保存。</div>
      <textarea v-model="propsText" class="input mono props-area" spellcheck="false" wrap="off" :disabled="!propsLoaded || propsSaving" placeholder="server.properties 内容…" @input="propsDirty = true"></textarea>

      <div class="section-title" style="margin-top: 14px"><Icon name="key" :size="15" /> 常用设置 · RCON（假人 BOT 用）</div>
      <div class="row wrap" style="gap: 10px; margin-top: 8px; align-items: flex-end">
        <label class="ctrl"><span class="tiny muted">游戏端口 server-port</span><input v-model="qPort" class="input num" style="width: 88px" /></label>
        <label class="ctrl"><span class="tiny muted">MOTD</span><input v-model="qMotd" class="input" style="width: 200px" /></label>
        <label class="ctrl"><span class="tiny muted">最大玩家</span><input v-model="qMaxPlayers" type="number" class="input num" style="width: 76px" /></label>
        <label class="row" style="gap: 4px; cursor: pointer"><input type="checkbox" v-model="qOnline" /> <span class="tiny">正版验证 online-mode</span></label>
        <label class="row" style="gap: 4px; cursor: pointer"><input type="checkbox" v-model="qRcon" /> <span class="tiny">启用 RCON（enable-rcon）</span></label>
        <label class="ctrl"><span class="tiny muted">RCON 端口</span><input v-model="qRconPort" type="number" class="input num" style="width: 86px" :disabled="!qRcon" /></label>
        <label class="ctrl"><span class="tiny muted">RCON 密码</span><input v-model="qRconPass" type="password" class="input mono" style="width: 150px" :disabled="!qRcon" placeholder="设置一个密码" /></label>
        <button class="btn sm primary" :disabled="!propsLoaded || propsSaving || isSelectedRunning" @click="applyQuick"><Icon name="check" :size="13" /> 写入并保存</button>
      </div>
      <div class="tiny muted" style="margin-top: 8px; line-height: 1.65">RCON 默认端口 25575；启用后可在「更多 → 假人 BOT」里用同一端口和密码连接，再用 Carpet 的 /player 指令生成假人。改动保存后需要重启服务端才生效。</div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const type = ref('vanilla');
const mcVersion = ref('');
const loaderVersion = ref('latest');
const memoryMb = ref(2048);
const servers = ref<any[]>([]);
const selected = ref('');
const consoleLines = ref<string[]>([]);
const command = ref('');
const loading = ref(true);
const creating = ref(false);
const createLog = ref('');
let poll = 0;

const propsLoaded = ref(false);
const propsSaving = ref(false);
const propsDirty = ref(false);
const propsText = ref('');
const qPort = ref('25565');
const qMotd = ref('');
const qMaxPlayers = ref(20);
const qOnline = ref(true);
const qRcon = ref(false);
const qRconPort = ref(25575);
const qRconPass = ref('');
const isSelectedRunning = computed(() => servers.value.find((x: any) => x.dir === selected.value)?.running === true);

function propValue(text: string, key: string): string | null {
  for (const raw of text.replace(/\r/g, '').split('\n')) {
    const line = raw.trim();
    if (!line || line.startsWith('#') || line.startsWith('!')) continue;
    const i = line.indexOf('=');
    if (i > 0 && line.slice(0, i).trim() === key) return line.slice(i + 1).trim();
  }
  return null;
}
function syncQuickFromText() {
  const t = propsText.value || '';
  qPort.value = propValue(t, 'server-port') ?? '25565';
  qMotd.value = propValue(t, 'motd') ?? 'A Minecraft Server';
  qMaxPlayers.value = Number(propValue(t, 'max-players') ?? 20) || 20;
  qOnline.value = (propValue(t, 'online-mode') ?? 'true').toLowerCase() !== 'false';
  qRcon.value = (propValue(t, 'enable-rcon') ?? 'false').toLowerCase() === 'true';
  qRconPort.value = Number(propValue(t, 'rcon.port') ?? 25575) || 25575;
  qRconPass.value = propValue(t, 'rcon.password') ?? '';
}
async function loadProps() {
  if (!selected.value) { propsLoaded.value = false; return; }
  try {
    const res = await invoke<any>('server.properties.get', { dir: selected.value });
    if (!res?.ok) { propsLoaded.value = false; toast(res?.error || '读取 server.properties 失败', 'error'); return; }
    propsText.value = res.text || '';
    syncQuickFromText();
    propsDirty.value = false;
    propsLoaded.value = true;
  } catch (e: any) { propsLoaded.value = false; toast(e.message, 'error'); }
}
function withProp(text: string, key: string, value: string): string {
  const lines = text.replace(/\r/g, '').split('\n');
  let found = false;
  for (let i = 0; i < lines.length; i++) {
    const t = lines[i].trim();
    if (!t || t.startsWith('#') || t.startsWith('!')) continue;
    const eq = t.indexOf('=');
    if (eq > 0 && t.slice(0, eq).trim() === key) { lines[i] = key + '=' + value; found = true; }
  }
  if (!found) {
    if (lines.length && lines[lines.length - 1] === '') lines.splice(lines.length - 1, 0, key + '=' + value);
    else lines.push(key + '=' + value);
  }
  let out = lines.join('\n');
  if (!out.endsWith('\n')) out += '\n';
  return out;
}
async function saveProps() {
  if (!selected.value || propsSaving.value) return;
  if (isSelectedRunning.value) { toast('服务端正在运行，先停止再保存配置', 'info'); return; }
  propsSaving.value = true;
  try {
    const res = await invoke<any>('server.properties.save', { dir: selected.value, text: propsText.value });
    if (res?.ok) {
      propsDirty.value = false; toast(res.message || '已保存', 'ok', 4000);
      if (res.info?.text !== undefined) { propsText.value = res.info.text; syncQuickFromText(); }
      await reload();
    } else toast(res?.error || '保存失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { propsSaving.value = false; }
}
async function applyQuick() {
  if (!selected.value || propsSaving.value) return;
  if (isSelectedRunning.value) { toast('服务端正在运行，先停止再改配置', 'info'); return; }
  const port = Number(qPort.value), rport = Number(qRconPort.value);
  if (!Number.isInteger(port) || port < 1 || port > 65535) { toast('游戏端口无效（1~65535）', 'error'); return; }
  if (qRcon.value && (!Number.isInteger(rport) || rport < 1 || rport > 65535)) { toast('RCON 端口无效（1~65535）', 'error'); return; }
  if (qRcon.value && !qRconPass.value.trim()) { toast('启用 RCON 需要设置密码', 'error'); return; }
  if (qRcon.value && qRconPass.value.includes('\n')) { toast('RCON 密码不能包含换行', 'error'); return; }
  let text = propsText.value || '';
  text = withProp(text, 'server-port', String(port));
  text = withProp(text, 'motd', (qMotd.value || '').replace(/\r?\n/g, '\\n'));
  text = withProp(text, 'max-players', String(Number(qMaxPlayers.value) || 20));
  text = withProp(text, 'online-mode', qOnline.value ? 'true' : 'false');
  text = withProp(text, 'enable-rcon', qRcon.value ? 'true' : 'false');
  if (qRcon.value) {
    text = withProp(text, 'rcon.port', String(rport));
    text = withProp(text, 'rcon.password', qRconPass.value);
  } else {
    // 关闭 RCON 时保留已写的密码不清空，只切开关
    if (propValue(text, 'rcon.port') === null) text = withProp(text, 'rcon.port', String(rport || 25575));
    if (propValue(text, 'rcon.password') === null) text = withProp(text, 'rcon.password', qRconPass.value || '');
  }
  propsText.value = text; syncQuickFromText();
  await saveProps();
}

const selectedName = computed(() => { const s = servers.value.find((x: any) => x.dir === selected.value); return s ? `${s.instance} · ${s.type} ${s.mcVersion}` : ''; });
const consoleText = computed(() => consoleLines.value.slice(-160).join('\n'));

async function reload() {
  try {
    const res = await invoke<any>('server.list');
    servers.value = res?.servers || [];
    if (selected.value && !servers.value.some((s: any) => s.dir === selected.value)) { selected.value = ''; consoleLines.value = []; }
  } catch (e: any) { toast(e.message, 'error'); }
  finally { loading.value = false; }
}
function onInst() { const i = instances.value.find((x: any) => x.name === instanceName.value); if (i) mcVersion.value = i.versionId || ''; }

async function create() {
  if (creating.value) return;
  creating.value = true; createLog.value = '正在准备服务端文件，首次需要下载，请稍候…';
  try {
    const res = await invoke<any>('server.create', { instance: instanceName.value, type: type.value, mcVersion: mcVersion.value || '', loaderVersion: loaderVersion.value || 'latest', memoryMb: memoryMb.value });
    if (res?.ok) {
      toast('服务端已创建', 'ok'); createLog.value = (res.logs || []).slice(-3).join('\n') || '完成';
      await reload();
      if (res.dir) await select({ dir: res.dir });
    } else { toast(res?.error || '创建失败', 'error', 6000); createLog.value = res?.error || ''; }
  } catch (e: any) { toast(e.message, 'error', 6000); createLog.value = e.message; }
  finally { creating.value = false; }
}

async function act(s: any, action: string, extra: any = {}) {
  try {
    const res = await invoke<any>('server.action', { dir: s.dir, action, ...extra });
    if (res?.ok) { if (res.message) toast(res.message, 'ok'); }
    else toast(res?.error || '操作失败', 'error', 6000);
    await reload();
    if (selected.value === s.dir) await refreshConsole();
  } catch (e: any) { toast(e.message, 'error'); }
}
async function remove(s: any) {
  await act(s, 'remove', { deleteFiles: false });
}
async function select(s: any) {
  selected.value = s.dir;
  propsLoaded.value = false; propsDirty.value = false;
  await refreshConsole();
  await loadProps();
}
async function refreshConsole() {
  if (!selected.value) return;
  try {
    const res = await invoke<any>('server.action', { dir: selected.value, action: 'console' });
    if (res?.ok) consoleLines.value = res.lines || [];
  } catch { /* ignore */ }
}
async function sendCommand() {
  const cmd = command.value.trim();
  if (!cmd || !selected.value) return;
  const s = servers.value.find((x: any) => x.dir === selected.value);
  if (!s) return;
  try {
    const res = await invoke<any>('server.action', { dir: s.dir, action: 'command', command: cmd });
    if (res?.ok) { command.value = ''; await refreshConsole(); } else toast(res?.error || '发送失败', 'error');
  } catch (e: any) { toast(e.message, 'error'); }
}

onMounted(async () => {
  try { const res = await invoke<any>('instances.list'); instances.value = res.instances || []; if (!instanceName.value && instances.value.length) instanceName.value = instances.value[0].name; onInst(); } catch { /* ignore */ }
  await reload();
  poll = window.setInterval(async () => { await reload(); if (selected.value) await refreshConsole(); }, 4000);
});
onUnmounted(() => window.clearInterval(poll));
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.create-card { padding: 14px 16px; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.mono { font-family: var(--mono); }
.list { display: flex; flex-direction: column; gap: 8px; margin-top: 12px; }
.srv { display: flex; align-items: center; gap: 12px; padding: 12px 14px; flex-wrap: wrap; }
.srv.sel { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.srv-ico { width: 36px; height: 36px; border-radius: 10px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; flex: none; }
.srv-name { font-size: 13.5px; font-weight: 600; }
.console { margin-top: 12px; padding: 14px 16px; }
.console-box { margin: 0; padding: 10px 12px; border-radius: 9px; background: var(--surface-2); border: 1px solid var(--border); height: 240px; overflow: auto; font-family: var(--mono); font-size: 11.5px; line-height: 1.55; white-space: pre-wrap; word-break: break-all; color: var(--text-2); }
.props-card { margin-top: 12px; padding: 14px 16px; margin-bottom: 20px; }
.props-area { display: block; width: 100%; height: 220px; resize: vertical; font-size: 12px; line-height: 1.55; white-space: pre; overflow: auto; tab-size: 4; }
</style>
