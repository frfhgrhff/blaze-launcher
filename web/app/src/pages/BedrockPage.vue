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

    </template>

    <div class="card res">
      <div class="section-title"><Icon name="sliders" :size="15" /> 存档互转（只迁移种子与生成设置）</div>
      <div class="tiny" style="margin: 6px 0 10px; line-height: 1.75; color: var(--warn)">{{ disclaimer }}</div>
      <div class="tiny muted" style="margin-bottom: 10px; line-height: 1.7">会依次让你选「源存档文件夹」和「输出位置」：转换结果写进输出位置下的新目录，绝不覆盖源存档。不依赖本机是否安装了基岩版。</div>
      <div class="row wrap" style="gap: 8px">
        <button class="btn sm primary" :disabled="converting" @click="convert('toBedrock')"><Icon :name="converting ? 'refresh' : 'chevron-right'" :size="13" :class="{ spin: converting }" /> Java 存档 → 基岩版</button>
        <button class="btn sm" :disabled="converting" @click="convert('toJava')"><Icon name="chevron-right" :size="13" /> 基岩版存档 → Java</button>
      </div>
      <div v-if="convertResult" class="card convert-result" :style="{ borderColor: convertResult.ok ? 'var(--ok)' : 'var(--danger)', color: convertResult.ok ? 'var(--ok)' : 'var(--danger)' }">
        <div style="white-space: pre-wrap; line-height: 1.7">{{ convertResult.message || convertResult.error }}</div>
        <div v-if="convertResult.outputDir" class="row wrap" style="gap: 8px; margin-top: 8px">
          <span class="tiny mono" style="color: var(--text-2); word-break: break-all; user-select: text">{{ convertResult.outputDir }}</span>
          <button class="btn sm" @click="openFolder(convertResult.outputDir)"><Icon name="folder" :size="13" /> 打开输出文件夹</button>
        </div>
      </div>
    </div>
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
const converting = ref(false);
const convertResult = ref<any>(null);
const disclaimer = ref('Java 与基岩版存档格式完全不同，没有官方无损转换。\n本功能只迁移「世界种子 + 生成设置 + 基础元数据」，导入后由游戏重新生成地形；建筑、红石、容器、实体会丢失。\n原始存档不会被修改，转换结果写入新目录。');

async function convert(direction: 'toBedrock' | 'toJava') {
  if (converting.value) return;
  converting.value = true; convertResult.value = null;
  try {
    const res = await invoke<any>('bedrock.convert', { direction }, 600000);
    if (res?.cancelled) return;
    if (res?.disclaimer) disclaimer.value = res.disclaimer;
    convertResult.value = res;
    if (res?.ok) toast('转换完成', 'ok');
    else toast(res?.error || res?.message || '转换失败', 'error', 6000);
  } catch (e: any) { convertResult.value = { ok: false, error: e.message }; toast(e.message, 'error', 5000); }
  finally { converting.value = false; }
}
function openFolder(path: string) { if (path) invoke('app.openFolder', { path }).catch(() => {}); }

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
.convert-result { padding: 12px 14px; margin-top: 12px; background: var(--surface-2); }
.mono { font-family: var(--mono); }
</style>
