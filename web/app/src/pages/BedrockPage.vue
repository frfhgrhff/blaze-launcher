<template>
  <div class="page bedrock">
    <div class="head">
      <div>
        <div class="page-title">基岩版</div>
        <div class="page-sub">Minecraft for Windows 与 Java 版相互独立：这里检测本机的基岩版本体、存档目录并启动</div>
      </div>
      <button class="btn" :disabled="loading" @click="reload"><Icon name="refresh" :size="14" :class="{ spin: loading }" /> 重新检测</button>
    </div>

    <div v-if="loading" class="card" style="padding: 18px; color: var(--text-2)"><Icon name="refresh" :size="14" class="spin" /> 正在检测本机是否安装 Minecraft for Windows…</div>
    <div v-else-if="error" class="card" style="padding: 18px; color: var(--danger)">{{ error }}</div>
    <template v-else>
      <div v-if="installs.length" class="list">
        <div v-for="i in installs" :key="i.name" class="card item">
          <div class="ico"><Icon name="box" :size="20" /></div>
          <div class="grow" style="min-width: 0">
            <div class="row" style="gap: 8px"><span class="name">{{ i.displayName }}</span><span class="chip ok">已安装</span><span class="chip num">{{ i.version }}</span></div>
            <div class="tiny muted mono ellipsis" style="margin-top: 3px">包名 {{ i.name }}</div>
            <div class="tiny muted mono ellipsis" style="margin-top: 2px" :title="i.installLocation">安装位置 {{ i.installLocation || '（商店版未给出路径）' }}</div>
            <div class="tiny muted mono ellipsis" style="margin-top: 2px" :title="i.worldsDir">存档目录 {{ i.worldsDir || '—' }}</div>
          </div>
          <button class="btn primary" @click="launch(i)"><Icon name="play" :size="14" /> 启动</button>
        </div>
      </div>
      <div v-else class="empty card">
        <div class="empty-icon"><Icon name="box" :size="20" /></div>
        <div class="empty-title">没有检测到 Minecraft for Windows</div>
        <div class="tiny">基岩版需要从 Microsoft Store 安装。安装后再点「重新检测」。</div>
        <button class="btn sm primary" @click="openStore"><Icon name="external" :size="13" /> 打开 Microsoft Store</button>
      </div>

      <div class="card res">
        <div class="section-title"><Icon name="package" :size="15" /> 基岩版资源</div>
        <div class="tiny muted" style="margin: 6px 0 10px">基岩版的附加资源（行为包、资源包、地图）在下面这些站点浏览。</div>
        <div class="row wrap" style="gap: 8px">
          <button class="btn sm" @click="open('https://www.curseforge.com/minecraft-bedrock')"><Icon name="external" :size="13" /> CurseForge 基岩版</button>
          <button class="btn sm" @click="open('https://mcpedl.com/')"><Icon name="external" :size="13" /> MCPEDL</button>
        </div>
      </div>

      <div class="card res">
        <div class="section-title"><Icon name="sliders" :size="15" /> 存档互转</div>
        <div class="tiny muted" style="margin: 6px 0 4px; line-height: 1.7">Java 存档 ↔ 基岩版存档的转换（旧界面的 SaveConverter）还没有搬到新版界面，需要时可以先在旧界面里完成。</div>
        <button class="btn sm" @click="openLegacy"><Icon name="external" :size="13" /> 用旧界面打开基岩版（含存档互转）</button>
      </div>
    </template>
  </div>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { toast } from '../store';

const loading = ref(true);
const error = ref('');
const installs = ref<any[]>([]);

async function reload() {
  loading.value = true; error.value = '';
  try {
    const res = await invoke<any>('bedrock.list');
    installs.value = res?.installs || [];
    if (!res?.ok) error.value = res?.error || '检测失败';
  } catch (e: any) { error.value = e.message; installs.value = []; }
  finally { loading.value = false; }
}
async function launch(i: any) {
  try {
    const res = await invoke<any>('bedrock.launch', { name: i.name });
    if (res?.ok) toast('已请求启动 ' + i.displayName, 'ok'); else toast(res?.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error'); }
}
function open(url: string) { invoke('app.openUrl', { url }).catch(() => {}); }
function openStore() { open('ms-windows-store://pdp/?productid=9NBLGGH2JHXJ'); }
function openLegacy() { invoke('app.openLegacy', { page: 'bedrock' }).catch(() => {}); }

onMounted(reload);
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.list { display: flex; flex-direction: column; gap: 10px; margin-bottom: 14px; }
.item { display: flex; align-items: center; gap: 12px; padding: 14px 16px; flex-wrap: wrap; }
.ico { width: 38px; height: 38px; border-radius: 11px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; flex: none; }
.name { font-size: 14px; font-weight: 600; }
.res { padding: 14px 16px; margin-top: 12px; }
.mono { font-family: var(--mono); }
</style>
