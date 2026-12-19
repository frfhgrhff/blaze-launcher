<template>
  <div class="page server">
    <div class="head">
      <div>
        <div class="page-title">服务器</div>
        <div class="page-sub">本地 Minecraft 服务端：新建、启动 / 停止、控制台指令。服务端文件放在游戏目录下，旧界面里的 RCON / 属性编辑等仍可在旧界面使用</div>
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
  await refreshConsole();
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
</style>
