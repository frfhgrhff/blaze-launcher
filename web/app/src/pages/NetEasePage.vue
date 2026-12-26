<template>
  <div class="page netease">
    <div class="card nebanner">
      <div class="section-title"><Icon name="info" :size="15" /> 关于连接网易中国版服务器（可行性说明）</div>
      <div class="tiny muted" style="line-height: 1.8; margin-top: 6px">
        本页只做「书签」：保存网易服务器地址，并用标准 Java 版参数 <span class="mono">--server</span> 尝试连接。网易中国版服务器使用网易自己的账号认证与协议，普通正版 / 离线账号直连会被拒绝；要进入通常需要修改客户端、注入或绕过其登录校验（俗称“脱壳 / 过检”），这属于逆向绕过第三方服务认证，违反网易用户协议、且随版本更新极易失效，本项目不做也不建议。可行的做法是使用网易官方启动器进入网易服务器，或连接普通的 Java 版服务器（服务器 / 联机页）。基岩版书签只会打开已安装的 Minecraft 基岩版，不会自动进入该服务器。
      </div>
    </div>

    <div class="head">
      <div>
        <div class="page-title">网易服务器</div>
        <div class="page-sub">记录常用服务器地址；Java 版实例点「直连启动」直接进入，基岩版条目可唤起 Minecraft for Windows</div>
      </div>
      <button class="btn" @click="reload"><Icon name="refresh" :size="14" /> 刷新</button>
    </div>

    <div class="card add-card">
      <div class="row wrap" style="align-items: flex-end; gap: 10px">
        <label class="ctrl grow" style="min-width: 150px"><span class="tiny muted">名称</span><input v-model="name" class="input" maxlength="40" placeholder="例如：起床战争" /></label>
        <label class="ctrl grow" style="min-width: 200px"><span class="tiny muted">服务器地址</span><input v-model="address" class="input" maxlength="120" placeholder="域名或 IP，例如 play.example.com 或 1.2.3.4:19132" /></label>
        <label class="ctrl"><span class="tiny muted">版本</span>
          <select v-model="edition" class="select" style="width: 120px"><option value="java">Java</option><option value="bedrock">基岩版</option></select>
        </label>
        <button class="btn primary" @click="add"><Icon name="plus" :size="14" /> 添加</button>
      </div>
      <div class="row" style="margin-top: 10px; gap: 8px; flex-wrap: wrap">
        <span class="tiny muted">Java 直连使用的实例</span>
        <select v-model="instanceName" class="select" style="width: 230px; height: 30px; font-size: 12px">
          <option value="">选择实例</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }}</option>
        </select>
      </div>
    </div>

    <div v-if="servers.length" class="list">
      <div v-for="s in servers" :key="s.name + s.address" class="card srv">
        <div class="srv-ico"><Icon :name="s.edition === 'bedrock' ? 'box' : 'server'" :size="19" /></div>
        <div class="grow" style="min-width: 0">
          <div class="row" style="gap: 8px"><span class="srv-name ellipsis">{{ s.name }}</span><span class="chip" :class="s.edition === 'bedrock' ? 'accent' : ''">{{ s.edition === 'bedrock' ? '基岩版' : 'Java' }}</span></div>
          <div class="tiny muted ellipsis num" style="margin-top: 2px">{{ s.address }}</div>
        </div>
        <div class="row" style="gap: 6px; flex-wrap: wrap; justify-content: flex-end">
          <button class="btn sm primary" :disabled="launching === s.address" @click="launch(s)"><Icon name="play" :size="13" /> {{ s.edition === 'bedrock' ? '唤起基岩版' : '直连启动' }}</button>
          <button class="btn sm" @click="copy(s.address)"><Icon name="copy" :size="13" /> 复制地址</button>
          <button class="btn sm ghost" @click="remove(s)"><Icon name="trash" :size="13" /> 删除</button>
        </div>
      </div>
    </div>
    <div v-else class="empty card">
      <div class="empty-icon"><Icon name="server" :size="20" /></div>
      <div class="empty-title">还没有网易服务器</div>
      <div class="tiny">上面的表单可以添加第一条。地址支持纯域名 / IP，带端口时用「主机:端口」。</div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const servers = ref<any[]>([]);
const name = ref('');
const address = ref('');
const edition = ref('java');
const launching = ref('');

async function reload() {
  try {
    const res = await invoke<any>('netease.list');
    servers.value = res?.servers || [];
  } catch (e: any) { toast(e.message, 'error'); }
}
async function add() {
  if (!name.value.trim() || !address.value.trim()) { toast('请填写名称和地址', 'info'); return; }
  try {
    const res = await invoke<any>('netease.add', { name: name.value, address: address.value, edition: edition.value });
    if (!res.ok) { toast(res.error || '添加失败', 'error'); return; }
    servers.value = res.servers || [];
    name.value = ''; address.value = '';
    toast('已添加', 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}
async function remove(s: any) {
  try { const res = await invoke<any>('netease.remove', { name: s.name, address: s.address }); servers.value = res.servers || []; }
  catch (e: any) { toast(e.message, 'error'); }
}
async function copy(t: string) {
  try { await navigator.clipboard.writeText(t); toast('已复制地址', 'ok'); } catch { toast('复制失败', 'warn'); }
}
async function launch(s: any) {
  launching.value = s.address;
  try {
    const res = await invoke<any>('netease.launch', { instance: instanceName.value, address: s.address, edition: s.edition });
    if (res?.ok) toast(s.edition === 'bedrock' ? '已唤起基岩版' : ('正在启动 ' + instanceName.value), 'ok');
    else toast(res?.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { launching.value = ''; }
}

onMounted(async () => {
  try { const res = await invoke<any>('instances.list'); instances.value = res.instances || []; if (!instanceName.value && instances.value.length) instanceName.value = instances.value[0].name; } catch { /* ignore */ }
  await reload();
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.add-card { padding: 14px 16px; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.list { display: flex; flex-direction: column; gap: 8px; margin-top: 12px; }
.srv { display: flex; align-items: center; gap: 12px; padding: 12px 14px; flex-wrap: wrap; }
.srv-ico { width: 36px; height: 36px; border-radius: 10px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; flex: none; }
.srv-name { font-size: 13.5px; font-weight: 600; }
.nebanner { padding: 12px 16px; margin-bottom: 14px; border-color: color-mix(in srgb, var(--warn) 35%, var(--border)); background: color-mix(in srgb, var(--warn) 6%, var(--surface)); }
</style>
