<template>
  <div class="page projection">
    <div class="head">
      <div>
        <div class="page-title">投影 · 蓝图库</div>
        <div class="page-sub">来自 MCS 蓝图站（mcschematic.top）的 Litematica / 投影结构文件</div>
      </div>
      <button class="btn" @click="openSite"><Icon name="external" :size="14" /> 打开蓝图站</button>
    </div>

    <div class="card toolbar">
      <div class="row">
        <span class="tiny muted">按实例筛选</span>
        <select v-model="instanceName" class="select" style="width: 210px">
          <option value="">全部（不按版本过滤）</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
        </select>
      </div>
      <div class="grow"></div>
      <span v-if="targetInstance" class="chip accent">
        只显示 ≤ {{ targetInstance.versionId }} 的投影
      </span>
      <span v-else class="tiny muted">不显示高于实例版本的投影（低版本打不开高版本投影）</span>
    </div>

    <div v-if="error" class="card pad" style="margin-top: 10px; border-color: var(--danger); color: var(--danger)">{{ error }}</div>

    <div v-if="loading && !items.length" class="grid" style="margin-top: 12px">
      <div v-for="i in 6" :key="i" class="skeleton" style="height: 210px; border-radius: 14px"></div>
    </div>

    <div v-else-if="items.length" class="grid" style="margin-top: 12px">
      <div v-for="b in items" :key="b.id" class="card bp">
        <div class="bp-cover">
          <img v-if="b.icon" :src="b.icon" loading="lazy" alt="" @error="b.icon = ''" />
          <Icon v-else name="cube" :size="34" />
        </div>
        <div class="bp-body">
          <div class="bp-title ellipsis" :title="b.title">{{ b.title }}</div>
          <div class="tiny muted ellipsis">{{ b.author || '未知作者' }}</div>
          <div class="row" style="gap: 6px; margin-top: 6px; flex-wrap: wrap">
            <span v-if="b.gameVersion" class="chip" :class="fits(b.gameVersion) ? 'ok' : 'warn'">{{ b.gameVersion }}</span>
            <span v-if="b.downloads" class="tiny muted num">{{ fmtCount(b.downloads) }} 下载</span>
          </div>
          <div class="bp-desc clamp2">{{ b.desc }}</div>
          <div class="bp-actions">
            <button class="btn sm primary" @click="open(b)"><Icon name="external" :size="13" /> 打开蓝图页</button>
            <button class="btn sm ghost" @click="copy(b.pageUrl)" title="复制链接"><Icon name="copy" :size="13" /></button>
          </div>
        </div>
      </div>
    </div>

    <div v-else-if="!loading" class="empty card" style="margin-top: 12px">
      <div class="empty-icon"><Icon name="cube" :size="20" /></div>
      <div class="empty-title">没有符合条件的投影</div>
      <div class="tiny">{{ targetInstance ? '当前实例版本下没有可用的投影；换一个实例或打开蓝图站浏览。' : '蓝图站暂时没有返回内容。' }}</div>
      <button class="btn sm" @click="openSite"><Icon name="external" :size="13" /> 去蓝图站看看</button>
    </div>

    <div v-if="totalPages > 1" class="pager">
      <button class="btn sm" :disabled="page <= 1 || loading" @click="go(page - 1)"><Icon name="chevron-left" :size="14" /> 上一页</button>
      <span class="tiny muted">第 {{ page }} / {{ totalPages }} 页 · 共 {{ total }} 个蓝图</span>
      <button class="btn sm" :disabled="page >= totalPages || loading" @click="go(page + 1)">下一页 <Icon name="chevron-right" :size="14" /></button>
    </div>

    <div class="note card">
      <div class="section-title"><Icon name="info" :size="15" /> 说明</div>
      <ul class="tiny muted note-list">
        <li>投影列表直接来自 <b>MCS 蓝图站</b> 的公开接口，不再走 CurseForge。</li>
        <li>选定实例后，<b>高于实例版本的投影会被隐藏</b>：低版本游戏打不开高版本的结构文件。</li>
        <li>下载与详情在蓝图站页面完成；安装到实例时请选择对应版本。</li>
      </ul>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const items = ref<any[]>([]);
const loading = ref(true);
const error = ref('');
const page = ref(1);
const totalPages = ref(1);
const total = ref(0);

const targetInstance = computed(() => instances.value.find((i: any) => i.name === instanceName.value));

function fits(v: string | null) {
  const inst = targetInstance.value?.versionId;
  if (!v || !inst) return true;
  const a = v.replace(/^v/i, '').split(/[-+ ]/)[0].split('.').map((x) => parseInt(x) || 0);
  const b = inst.replace(/^v/i, '').split(/[-+ ]/)[0].split('.').map((x) => parseInt(x) || 0);
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const x = a[i] || 0, y = b[i] || 0;
    if (x !== y) return x < y;
  }
  return true;
}

async function load(p = 1) {
  loading.value = true; error.value = '';
  page.value = p;
  try {
    const res = await invoke<any>('download.search', {
      source: 'blueprint', kind: 'schematic', instance: instanceName.value || '',
      offset: (p - 1) * 24, limit: 24,
    });
    if (res.error) error.value = '蓝图站返回错误：' + res.error;
    items.value = res.items || [];
    total.value = res.total || 0;
    totalPages.value = res.totalPages || 1;
  } catch (e: any) { error.value = e.message; items.value = []; }
  finally { loading.value = false; }
}

function go(p: number) { load(p); }
function open(b: any) { invoke('app.openUrl', { url: b.pageUrl }).catch(() => {}); }
function openSite() { invoke('app.openUrl', { url: 'https://www.mcschematic.top/topics/litematica-blueprints' }).catch(() => {}); }
function fmtCount(n: number) {
  if (!n) return '0';
  if (n >= 1e8) return (n / 1e8).toFixed(1) + ' 亿';
  if (n >= 1e4) return (n / 1e4).toFixed(1) + ' 万';
  return String(n);
}
async function copy(t: string) {
  try { await navigator.clipboard.writeText(t); toast('已复制链接', 'ok'); } catch { toast('复制失败', 'warn'); }
}

watch(instanceName, () => load(1));

onMounted(async () => {
  try {
    const res = await invoke<any>('instances.list');
    instances.value = res.instances || [];
  } catch { /* ignore */ }
  await load(1);
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.toolbar { display: flex; align-items: center; gap: 10px; padding: 10px 14px; flex-wrap: wrap; }
.grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(250px, 1fr)); gap: 12px; }
.bp { overflow: hidden; display: flex; flex-direction: column; transition: box-shadow var(--dur) var(--ease), transform var(--dur) var(--ease); }
.bp:hover { box-shadow: var(--shadow-2); }
.bp-cover { height: 120px; background: var(--surface-3); display: flex; align-items: center; justify-content: center; color: var(--text-3); overflow: hidden; }
.bp-cover img { width: 100%; height: 100%; object-fit: cover; }
.bp-body { padding: 12px 14px 14px; display: flex; flex-direction: column; gap: 2px; flex: 1; }
.bp-title { font-size: 13.5px; font-weight: 600; }
.bp-desc { font-size: 12px; color: var(--text-3); line-height: 1.55; margin-top: 6px; flex: 1; }
.bp-actions { display: flex; gap: 6px; margin-top: 10px; }
.pager { display: flex; align-items: center; justify-content: center; gap: 12px; padding: 16px 0; }
.note { margin-top: 14px; padding: 14px 16px; }
.note-list { margin: 8px 0 0; padding-left: 18px; display: flex; flex-direction: column; gap: 4px; line-height: 1.7; }
</style>
