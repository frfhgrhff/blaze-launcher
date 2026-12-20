<template>
  <div class="page download">
    <div class="head">
      <div>
        <div class="page-title">资源</div>
        <div class="page-sub">搜索模组、整合包、资源包、光影与地图，一键安装到实例</div>
      </div>
    </div>

    <div class="kind-row">
      <button v-for="k in kinds" :key="k.key" class="kind" :class="{ on: kind === k.key }" @click="setKind(k.key)">
        <Icon :name="k.icon" :size="16" /> {{ k.label }}
      </button>
      <div class="grow"></div>
      <button class="btn sm ghost" @click="navigate('projection')"><Icon name="cube" :size="14" /> 投影蓝图库 →</button>
    </div>

    <div class="card toolbar">
      <div class="search-box">
        <Icon name="search" :size="16" class="muted" />
        <input v-model="query" class="search-input" :placeholder="'搜索' + kindLabel + '…'" @keyup.enter="search(true)" />
      </div>
      <select v-model="instanceName" class="select" style="width: 190px" title="安装目标实例">
        <option value="">不指定实例</option>
        <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }}</option>
      </select>
      <select v-model="sort" class="select" style="width: 120px" @change="search(true)">
        <option value="popular">热门</option>
        <option value="downloads">下载量</option>
        <option value="updated">最近更新</option>
      </select>
      <button class="btn primary" :disabled="searching" @click="search(true)">
        <Icon :name="searching ? 'refresh' : 'search'" :size="15" :class="{ spin: searching }" /> 搜索
      </button>
    </div>

    <div class="source-row">
      <div class="seg">
        <button class="seg-btn" :class="{ on: source === 'modrinth' }" :disabled="kind === 'world'" @click="setSource('modrinth')">Modrinth</button>
        <button class="seg-btn" :class="{ on: source === 'curseforge' }" @click="setSource('curseforge')">CurseForge</button>
      </div>
      <span v-if="source === 'curseforge'" class="tiny muted">
        <Icon name="refresh" :size="12" style="display: inline-block; vertical-align: -2px" /> 快速通道：复用下载服务的 IPv4 优先连接池 + 自动解压 + 结果缓存（15 秒超时；镜像不稳时可切回 Modrinth 或在设置里填 CurseForge API Key）
      </span>
      <span v-else-if="kind === 'world'" class="tiny muted">地图只支持 CurseForge</span>
      <span v-if="targetInstance" class="chip accent">筛选：{{ targetInstance.versionId }}<template v-if="targetInstance.loaders?.length"> · {{ targetInstance.loaders[0] }}</template></span>
    </div>

    <div v-if="error" class="card pad" style="border-color: var(--danger); color: var(--danger); margin-top: 10px">{{ error }}</div>

    <div v-if="searching && !items.length" class="list" style="margin-top: 12px">
      <div v-for="i in 5" :key="i" class="skeleton" style="height: 76px; border-radius: 12px"></div>
    </div>

    <div v-else-if="items.length" class="results">
      <div v-for="h in items" :key="h.source + h.id" class="card result">
        <div class="result-icon">
          <img v-if="h.icon" :src="h.icon" loading="lazy" alt="" @error="h.icon = ''" />
          <Icon v-else :name="kind === 'mod' ? 'package' : kind === 'shader' ? 'sparkles' : kind === 'resourcepack' ? 'image' : kind === 'world' ? 'map' : 'cube'" :size="22" />
        </div>
        <div class="grow">
          <div class="row" style="gap: 8px">
            <div class="result-title ellipsis">{{ h.title }}</div>
            <span class="chip">{{ h.source === 'curseforge' ? 'CF' : 'MR' }}</span>
          </div>
          <div class="tiny muted ellipsis">{{ h.author || '未知作者' }}<template v-if="h.downloads"> · {{ fmtCount(h.downloads) }} 次下载</template></div>
          <div class="result-desc clamp2">{{ h.desc }}</div>
        </div>
        <button class="btn sm primary" @click="askInstall(h)"><Icon name="download" :size="13" /> 安装</button>
      </div>

      <div class="pager">
        <button class="btn sm" :disabled="offset === 0 || searching" @click="page(-1)"><Icon name="chevron-left" :size="14" /> 上一页</button>
        <span class="tiny muted">第 {{ offset / limit + 1 }} 页</span>
        <button class="btn sm" :disabled="!hasMore || searching" @click="page(1)">下一页 <Icon name="chevron-right" :size="14" /></button>
      </div>
    </div>

    <div v-else-if="!searching" class="empty card" style="margin-top: 12px">
      <div class="empty-icon"><Icon name="search" :size="20" /></div>
      <div class="empty-title">{{ searched ? '没有找到结果' : '输入关键词开始搜索' }}</div>
      <div class="tiny">例如 sodium、iris、create、better fps…</div>
    </div>

    <!-- 安装确认 -->
    <Modal :open="!!pending" :title="'安装 ' + (pending?.title || '')" :width="480" @close="pending = null">
      <div v-if="pending">
        <div class="row" style="gap: 12px; align-items: flex-start">
          <div class="result-icon"><Icon name="package" :size="20" /></div>
          <div class="grow">
            <div style="font-weight: 600">{{ pending.title }}</div>
            <div class="tiny muted" style="margin-top: 4px">{{ pending.desc }}</div>
          </div>
        </div>
        <div class="install-target">
          <div class="tiny muted">安装到</div>
          <select v-model="instanceName" class="select" style="width: 100%; margin-top: 6px">
            <option value="" disabled>选择实例</option>
            <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
          </select>
          <div class="tiny muted" style="margin-top: 6px">
            会把文件放到实例的 mods / resourcepacks / shaderpacks 目录，并记录来源以便日后检查更新。
          </div>
        </div>
      </div>
      <template #footer>
        <button class="btn" @click="pending = null">取消</button>
        <button class="btn primary" :disabled="!instanceName || installing" @click="doInstall">
          <Icon :name="installing ? 'refresh' : 'download'" :size="14" :class="{ spin: installing }" />
          {{ installing ? '正在安装…' : '确认安装' }}
        </button>
      </template>
    </Modal>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import Modal from '../components/Modal.vue';
import { invoke } from '../bridge';
import { state, navigate, toast } from '../store';

const kinds = [
  { key: 'mod', label: '模组', icon: 'package' },
  { key: 'modpack', label: '整合包', icon: 'box' },
  { key: 'resourcepack', label: '资源包', icon: 'image' },
  { key: 'shader', label: '光影', icon: 'sparkles' },
  { key: 'world', label: '地图', icon: 'map' },
];
const kind = ref('mod');
const kindLabel = computed(() => kinds.find((k) => k.key === kind.value)?.label || '');
const source = ref<'modrinth' | 'curseforge'>('modrinth');
const query = ref('');
const sort = ref('popular');
const limit = 24;
const offset = ref(0);
const items = ref<any[]>([]);
const searching = ref(false);
const searched = ref(false);
const error = ref('');
const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const pending = ref<any>(null);
const installing = ref(false);
const hasMore = ref(false);

const targetInstance = computed(() => instances.value.find((i: any) => i.name === instanceName.value));

function setKind(k: string) {
  kind.value = k;
  if (k === 'world') source.value = 'curseforge';
  search(true);
}
function setSource(s: 'modrinth' | 'curseforge') { source.value = s; search(true); }

function page(d: number) {
  offset.value = Math.max(0, offset.value + d * limit);
  search(false);
}

async function search(reset: boolean) {
  if (reset) { offset.value = 0; items.value = []; }
  searching.value = true; error.value = ''; searched.value = true;
  try {
    const res = await invoke<any>('download.search', {
      source: source.value, kind: kind.value, query: query.value, sort: sort.value,
      offset: offset.value, limit, instance: instanceName.value || '',
    });
    if (res.error) error.value = res.error;
    items.value = res.items || [];
    hasMore.value = items.value.length >= limit;
  } catch (e: any) { error.value = e.message; items.value = []; }
  finally { searching.value = false; }
}

function askInstall(h: any) {
  if (!instanceName.value && state.info?.selectedInstance) instanceName.value = state.info.selectedInstance;
  pending.value = h;
}

async function doInstall() {
  if (!pending.value || installing.value) return;
  if (!instanceName.value) { toast('先选一个实例', 'warn'); return; }
  installing.value = true;
  try {
    const res = await invoke<any>('download.install', {
      source: pending.value.source, kind: pending.value.kind || kind.value,
      instance: instanceName.value, hit: pending.value,
    });
    if (res.ok) { toast(res.message || '安装完成', 'ok'); pending.value = null; }
    else toast(res.message || res.error || '安装失败', 'error', 6000);
  } catch (e: any) { toast(e.message, 'error', 6000); }
  finally { installing.value = false; }
}

function fmtCount(n: number) {
  if (!n) return '0';
  if (n >= 1e8) return (n / 1e8).toFixed(1) + ' 亿';
  if (n >= 1e4) return (n / 1e4).toFixed(1) + ' 万';
  return String(n);
}

watch(instanceName, () => { if (searched.value) search(true); });

onMounted(async () => {
  try {
    const res = await invoke<any>('instances.list');
    instances.value = res.instances || [];
    if (!instanceName.value) instanceName.value = state.info?.selectedInstance || res.instances?.[0]?.name || '';
  } catch { /* ignore */ }
  search(true);
});
</script>

<style scoped>
.head { margin-bottom: 14px; }
.kind-row { display: flex; align-items: center; gap: 6px; margin-bottom: 12px; }
.kind { display: inline-flex; align-items: center; gap: 6px; height: 34px; padding: 0 13px; border-radius: 9px; border: 1px solid transparent; background: transparent; color: var(--text-2); font-size: 13px; font-weight: 500; cursor: pointer; transition: background var(--dur) var(--ease), color var(--dur) var(--ease); }
.kind:hover { background: var(--surface-3); color: var(--text); }
.kind.on { background: var(--accent-soft); color: var(--accent-text); font-weight: 600; }
.toolbar { display: flex; align-items: center; gap: 8px; padding: 10px; }
.search-box { display: flex; align-items: center; gap: 8px; height: 34px; padding: 0 12px; border-radius: 9px; border: 1px solid var(--border); background: var(--surface-2); flex: 1; min-width: 160px; }
.search-input { border: none; outline: none; background: transparent; color: var(--text); flex: 1; min-width: 0; }
.source-row { display: flex; align-items: center; gap: 10px; margin-top: 10px; flex-wrap: wrap; }
.seg { display: inline-flex; background: var(--surface-3); border-radius: 9px; padding: 2px; }
.seg-btn { border: none; background: transparent; color: var(--text-2); padding: 0 12px; height: 28px; border-radius: 7px; cursor: pointer; font-size: 12px; font-weight: 500; }
.seg-btn.on { background: var(--surface); color: var(--text); box-shadow: var(--shadow-1); }
.seg-btn:disabled { opacity: 0.4; cursor: not-allowed; }
.results { display: flex; flex-direction: column; gap: 8px; margin-top: 12px; }
.result { display: flex; align-items: center; gap: 12px; padding: 12px 14px; transition: box-shadow var(--dur) var(--ease); }
.result:hover { box-shadow: var(--shadow-2); }
.result-icon { width: 46px; height: 46px; border-radius: 12px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; flex: none; overflow: hidden; }
.result-icon img { width: 100%; height: 100%; object-fit: cover; }
.result-title { font-size: 13.5px; font-weight: 600; }
.result-desc { font-size: 12px; color: var(--text-3); line-height: 1.55; margin-top: 3px; }
.pager { display: flex; align-items: center; justify-content: center; gap: 12px; padding: 12px 0; }
.install-target { margin-top: 16px; padding-top: 14px; border-top: 1px solid var(--border); }
</style>
