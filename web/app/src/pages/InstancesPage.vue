<template>
  <div class="page instances">
    <!-- ============ 列表视图 ============ -->
    <template v-if="!currentName">
      <div class="head">
        <div>
          <div class="page-title">实例库</div>
          <div class="page-sub">管理所有已安装的游戏实例</div>
        </div>
        <div class="row">
          <button class="icon-btn" title="刷新" @click="loadList"><Icon name="refresh" :size="17" /></button>
          <button class="btn primary" @click="navigate('install')"><Icon name="plus" :size="15" /> 安装版本</button>
        </div>
      </div>

      <div class="toolbar">
        <div class="search-box">
          <Icon name="search" :size="16" class="muted" />
          <input v-model="keyword" class="search-input" placeholder="搜索实例名、版本或加载器" />
        </div>
        <span class="tiny muted">{{ filtered.length }} 个实例</span>
      </div>

      <div v-if="loading" class="grid">
        <div v-for="i in 4" :key="i" class="skeleton" style="height: 116px; border-radius: 14px"></div>
      </div>

      <div v-else-if="filtered.length" class="grid">
        <div v-for="i in filtered" :key="i.name" class="card inst-card" :class="{ selected: i.selected }" @click="open(i.name)">
          <div class="inst-top">
            <div class="inst-icon"><img :src="loaderIcon(i)" alt="" draggable="false" /></div>
            <div class="grow">
              <div class="inst-name ellipsis">{{ i.displayName || i.name }}</div>
              <div class="tiny muted ellipsis"><img class="ver-type-ico" :src="versionIcon(i.versionId).src" :title="versionIcon(i.versionId).label" :alt="versionIcon(i.versionId).label" draggable="false" />{{ i.versionId }}<template v-if="i.loaders?.length"> · {{ i.loaders.join(' / ') }}</template></div>
            </div>
            <span v-if="i.running" class="chip ok">运行中</span>
            <span v-else-if="i.selected" class="chip accent">当前</span>
          </div>
          <div class="inst-meta">
            <span class="tiny muted">{{ fmtTime(i.lastModified) }}</span>
            <span class="tiny muted num">{{ fmtBytes(i.sizeBytes) }}</span>
          </div>
          <div class="inst-actions">
            <button class="btn sm primary" :disabled="launching || state.info?.running" @click.stop="launch(i)">
              <Icon name="play" :size="13" /> 启动
            </button>
            <button class="btn sm ghost" @click.stop="open(i.name)">详情 <Icon name="chevron-right" :size="13" /></button>
          </div>
        </div>
      </div>

      <div v-else class="empty card">
        <div class="empty-icon"><Icon name="library" :size="20" /></div>
        <div class="empty-title">{{ keyword ? '没有匹配的实例' : '还没有实例' }}</div>
        <div class="tiny">{{ keyword ? '换个关键词试试' : '去「安装版本」下载一个，或导入已有版本。' }}</div>
      </div>
    </template>

    <!-- ============ 详情视图 ============ -->
    <template v-else>
      <div class="detail-head">
        <button class="icon-btn" title="返回" @click="back"><Icon name="arrowLeft" :size="18" /></button>
        <div class="inst-icon big"><img :src="loaderIcon(detail || { loaders: detail?.loaders, versionId: detail?.versionId })" alt="" draggable="false" /></div>
        <div class="grow">
          <div class="page-title ellipsis" style="font-size: 19px">{{ detail?.displayName || currentName }}</div>
          <div class="row wrap" style="margin-top: 4px; gap: 6px">
            <span class="chip accent">{{ detail?.versionId }}</span>
            <span v-for="l in detail?.loaders || []" :key="l" class="chip">{{ l }}</span>
            <span v-if="detail?.isExternal" class="chip">外部版本</span>
            <span v-if="detail?.running" class="chip ok">运行中</span>
          </div>
        </div>
        <div class="row">
          <button class="btn" @click="openFolder"><Icon name="folder" :size="15" /> 打开文件夹</button>
          <button v-if="detail?.running" class="btn danger" @click="stopGame"><Icon name="stop" :size="14" /> 停止</button>
          <button v-else class="btn primary" :disabled="launching || state.info?.running" @click="launch(detail)">
            <Icon name="play" :size="14" /> 启动
          </button>
        </div>
      </div>

      <div class="tabs">
        <button v-for="t in tabs" :key="t.key" class="tab" :class="{ active: tab === t.key }" @click="tab = t.key">
          <Icon :name="t.icon" :size="15" /> {{ t.label }}
          <span v-if="t.count !== undefined" class="tab-count num">{{ t.count }}</span>
        </button>
      </div>

      <div v-if="loadingDetail" class="detail-body">
        <div class="skeleton" style="height: 120px; border-radius: 14px"></div>
      </div>

      <div v-else-if="detail" class="detail-body">
        <!-- 概览 -->
        <template v-if="tab === 'overview'">
          <div class="info-grid">
            <div class="card pad"><div class="tiny muted">游戏版本</div><div class="info-val">{{ detail.versionId }}</div></div>
            <div class="card pad"><div class="tiny muted">加载器</div><div class="info-val">{{ detail.loaders?.length ? detail.loaders.join(' / ') : '原版' }}</div></div>
            <div class="card pad"><div class="tiny muted">占用空间</div><div class="info-val num">{{ fmtBytes(detail.sizeBytes) }}</div></div>
            <div class="card pad"><div class="tiny muted">最后修改</div><div class="info-val">{{ fmtTime(detail.lastModified) }}</div></div>
          </div>
          <div class="card pad" style="margin-top: 12px">
            <div class="section-title"><Icon name="folder" :size="15" /> 位置</div>
            <div class="mono path" style="margin-top: 8px">{{ detail.contentRoot }}</div>
            <div class="row" style="margin-top: 10px">
              <button class="btn sm" @click="copy(detail.contentRoot)"><Icon name="copy" :size="13" /> 复制路径</button>
              <button class="btn sm" @click="setCurrent"><Icon name="check" :size="13" /> 设为当前实例</button>
            </div>
          </div>
          <div v-if="detail.description" class="card pad" style="margin-top: 12px">
            <div class="tiny muted">说明</div>
            <div style="margin-top: 4px">{{ detail.description }}</div>
          </div>
        </template>

        <!-- 世界 -->
        <template v-else-if="tab === 'worlds'">
          <div v-if="detail.worlds?.length" class="list">
            <div v-for="w in detail.worlds" :key="w.folder" class="card list-row">
              <div class="tile-icon world"><Icon name="globe" :size="18" /></div>
              <div class="grow">
                <div class="list-title">{{ w.name }}</div>
                <div class="tiny muted">{{ w.version || '' }} · {{ w.gameMode || '' }} · 种子 {{ w.seed }} · {{ fmtTime(w.lastPlayed) }}</div>
              </div>
              <button class="btn sm" @click="copy(String(w.seed))"><Icon name="copy" :size="13" /> 种子</button>
              <button class="btn sm primary" :disabled="launching || state.info?.running" @click="launch(detail, w.folder, '')">
                <Icon name="play" :size="13" /> 直进存档
              </button>
            </div>
          </div>
          <div v-else class="empty card">
            <div class="empty-title">这个实例还没有存档</div>
            <div class="tiny">进入游戏创建一个世界后，会出现在这里。</div>
          </div>
        </template>

        <!-- 原理图（投影） -->
        <template v-else-if="tab === 'schematics'">
          <div v-if="detail.schematics?.length" class="list">
            <div v-for="s in detail.schematics" :key="s.file" class="card list-row">
              <div class="tile-icon"><Icon name="cube" :size="17" /></div>
              <div class="grow">
                <div class="list-title ellipsis">{{ s.file }}</div>
                <div class="tiny muted">{{ fmtBytes(s.size) }} · {{ fmtTime(s.modified) }}</div>
              </div>
              <button class="btn sm primary" @click="openSchematic(s)"><Icon name="cube" :size="13" /> 在 3D 中打开</button>
            </div>
          </div>
          <div v-else class="empty card">
            <div class="empty-title">这个实例还没有原理图 / 投影</div>
            <div class="tiny">把 .litematic / .schem / .schematic / .nbt 放进实例的 <span class="mono">schematics</span> 文件夹，或直接拖进启动器窗口预览。</div>
          </div>
        </template>

        <!-- 模组 -->
        <template v-else-if="tab === 'mods'">
          <div v-if="detail.mods?.length" class="card mod-health" :class="modHealth.missing.length ? 'warn' : 'ok-card'">
            <div class="row" style="gap: 6px; align-items: center; flex-wrap: wrap">
              <Icon :name="modHealth.missing.length ? 'alert' : 'check'" :size="15" />
              <b>依赖检查</b>
              <span class="tiny muted">已解析 {{ modHealth.checked }} 个启用模组的元数据<span v-if="modHealth.disabled">（另有 {{ modHealth.disabled }} 个已禁用）</span>，检查其中声明的必需前置</span>
            </div>
            <div v-if="modHealth.missing.length" class="row wrap" style="gap: 4px; margin-top: 6px">
              <span v-for="(x, i) in modHealth.missing" :key="i" class="chip warn" style="height: 22px; font-size: 11px">{{ x.name || x.id }} 需要 {{ x.need.join('、') }}</span>
            </div>
            <div v-else class="tiny muted" style="margin-top: 4px">没有发现缺少的必需前置。<template v-if="modHealth.unknown">有 {{ modHealth.unknown }} 个 jar 没识别出 mod 元数据，未参与检查。</template></div>
          </div>
          <div v-if="detail.mods?.length" class="list">
            <div v-for="m in detail.mods" :key="m.file" class="card list-row">
              <div class="tile-icon" :title="m.description || m.file"><Icon name="package" :size="17" /></div>
              <div class="grow" style="min-width: 0">
                <div class="row" style="gap: 6px; align-items: center; flex-wrap: wrap">
                  <span class="list-title ellipsis" style="max-width: 100%">{{ m.hasMeta && m.name ? m.name : m.file }}</span>
                  <span v-if="m.hasMeta && m.version" class="chip" style="height: 18px; font-size: 10px">{{ m.version }}</span>
                  <span v-if="m.hasMeta && m.loader" class="chip accent" style="height: 18px; font-size: 10px">{{ m.loader }}</span>
                  <span v-if="m.hasMeta && m.authors?.length" class="tiny muted">by {{ m.authors.slice(0, 3).join('、') }}</span>
                </div>
                <div class="tiny muted ellipsis" style="margin-top: 1px">{{ m.file }} · {{ fmtBytes(m.size) }} · {{ m.enabled ? '已启用' : '已禁用' }}</div>
                <div v-if="m.hasMeta && m.description" class="tiny muted mod-desc" :title="m.description">{{ m.description }}</div>
                <div v-if="m.hasMeta && m.dependencies?.length" class="tiny muted ellipsis" style="margin-top: 2px" title="声明的必需依赖">需要：{{ m.dependencies.map((d: any) => d.id + (d.versionRange && d.versionRange !== '*' ? ' ' + d.versionRange : '')).join(' · ') }}</div>
              </div>
              <button class="switch" :class="{ on: m.enabled }" :title="m.enabled ? '点击禁用' : '点击启用'" @click="toggleMod(m)"></button>
            </div>
          </div>
          <div v-else class="empty card">
            <div class="empty-title">还没有模组</div>
            <div class="tiny">到「资源」页搜索并安装模组，会自动放到这个实例的 mods 目录。</div>
          </div>
        </template>

        <!-- 服务器 -->
        <template v-else-if="tab === 'servers'">
          <div class="section-title" style="margin-bottom: 8px"><Icon name="link" :size="15" /> 游戏内保存的服务器 <span class="tiny muted" style="font-weight: 400">来自 servers.dat，不只是本启动器开的</span></div>
          <div v-if="detail.savedServers?.length" class="list">
            <div v-for="s in detail.savedServers" :key="s.name + s.ip" class="card list-row">
              <div class="tile-icon server"><Icon name="link" :size="17" /></div>
              <div class="grow">
                <div class="list-title">{{ s.name }}</div>
                <div class="tiny muted ellipsis">{{ s.ip }}</div>
              </div>
              <button class="btn sm primary" :disabled="launching || state.info?.running" @click="launch(detail, '', s.ip)">
                <Icon name="play" :size="13" /> 直进服务器
              </button>
            </div>
          </div>
          <div v-else class="empty card" style="margin-bottom: 16px">
            <div class="empty-title">servers.dat 里没有服务器</div>
            <div class="tiny">在游戏里添加过服务器（或加入过别人的服务器）后，这里就能直接进。</div>
          </div>

          <div class="section-title" style="margin: 16px 0 8px"><Icon name="server" :size="15" /> 本启动器创建的本地服务器</div>
          <div v-if="detail.localServers?.length" class="list">
            <div v-for="s in detail.localServers" :key="s.dir" class="card list-row">
              <div class="tile-icon server"><Icon name="server" :size="17" /></div>
              <div class="grow">
                <div class="list-title">{{ s.type }} {{ s.mcVersion }}</div>
                <div class="tiny muted ellipsis">{{ s.dir }}</div>
              </div>
              <span v-if="s.running" class="chip ok">运行中</span>
            </div>
          </div>
          <div v-else class="empty card">
            <div class="empty-title">还没有本地服务器</div>
            <div class="tiny">可以在「更多 → 服务器」里创建。</div>
          </div>
        </template>
      </div>
    </template>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, navigate, toast, fmtBytes, fmtTime } from '../store';
import { versionIcon } from '../versionIcons';

const instances = ref<any[]>([]);
const loading = ref(true);
const keyword = ref('');
const launching = ref(false);
const tab = ref('overview');
const detail = ref<any>(null);
const loadingDetail = ref(false);

/** 模组依赖检查：用 Rust 解析出的 id / provides / dependencies 判断启用模组的必需前置是否缺失。 */
const modHealth = computed(() => {
  const mods: any[] = detail.value?.mods || [];
  const enabled = mods.filter((m) => m.enabled && m.hasMeta);
  const provided = new Set<string>();
  for (const m of enabled) {
    if (m.id) provided.add(String(m.id).toLowerCase());
    for (const p of (m.provides || [])) provided.add(String(p).toLowerCase());
  }
  // 常见的内置 / 捆绑提供者（避免误报）：
  //  · Fabric API 聚合 jar 内嵌全部 fabric-* 子模块； · MixinExtras 随 Fabric Loader 内置；
  //  · Xaero 两个地图模组各自内置 xaerolib； · WorldEditCUI 协议由 WorldEdit 自身捆绑。
  const fabricApiPresent = provided.has('fabric-api') || provided.has('fabric');
  const isVirtualProvided = (id0: string) => {
    const id = id0.toLowerCase();
    if (fabricApiPresent && (id.startsWith('fabric-') || id.startsWith('quilt-'))) return true;
    if (id === 'mixinextras' || id === 'mixinextras-fabric' || id === 'fabricloader') return true;
    if (id === 'xaerolib' && (provided.has('xaeroworldmap') || provided.has('xaerominimap'))) return true;
    if (id.endsWith('_protocol') && provided.has('worldedit')) return true;
    return false;
  };
  const missing: any[] = [];
  for (const m of enabled) {
    const need: string[] = [];
    for (const d of (m.dependencies || [])) {
      if (!d.mandatory || !d.id) continue;
      const did = String(d.id);
      if (!provided.has(did.toLowerCase()) && !isVirtualProvided(did)) need.push(did);
    }
    if (need.length) missing.push({ id: m.id, name: m.name || m.file, need: [...new Set(need)] });
  }
  return { checked: enabled.length, missing, disabled: mods.filter((m) => !m.enabled).length, unknown: mods.filter((m) => !m.hasMeta).length };
});

const currentName = computed(() => state.detail);
function loaderIcon(i: any): string {
  const ls = (i?.loaders || []).map((x: string) => String(x).toLowerCase());
  const base = '/legacy-icons/icons/';
  if (ls.some((l: string) => l.includes('neoforge'))) return base + 'neoforge.png';
  if (ls.some((l: string) => l.includes('fabric') || l.includes('quilt'))) return base + (ls.some((l: string) => l.includes('quilt')) ? 'quilt.png' : 'fabric.png');
  if (ls.some((l: string) => l.includes('forge'))) return base + 'forge.png';
  // 原版 / 未知加载器：用旧版自带的等距方块图标（草方块 = 正式版、命令方块 = 快照…）
  if (/snapshot|pre|rc|beta|alpha/i.test(String(i?.versionId || ''))) return base + 'ver-snapshot.png';
  return base + 'ver-vanilla.png';
}

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase();
  if (!k) return instances.value;
  return instances.value.filter((i: any) =>
    (i.name || '').toLowerCase().includes(k) ||
    (i.displayName || '').toLowerCase().includes(k) ||
    (i.versionId || '').toLowerCase().includes(k) ||
    (i.loaders || []).join(' ').toLowerCase().includes(k));
});

const tabs = computed(() => [
  { key: 'overview', label: '概览', icon: 'info' },
  { key: 'worlds', label: '世界', icon: 'globe', count: detail.value?.worlds?.length },
  { key: 'mods', label: '模组', icon: 'package', count: detail.value?.mods?.length },
  { key: 'schematics', label: '原理图', icon: 'cube', count: detail.value?.schematics?.length },
  { key: 'servers', label: '服务器', icon: 'server', count: (detail.value?.savedServers?.length || 0) + (detail.value?.localServers?.length || 0) },
]);

function openSchematic(s: any) {
  const root = String(detail.value?.contentRoot || '').replace(/[\\/]+$/, '');
  const sep = root.includes('/') && !root.includes('\\') ? '/' : '\\';
  state.pendingProjection = { path: root + sep + 'schematics' + sep + s.file, name: s.file };
  navigate('projection');
}

async function loadList() {
  loading.value = true;
  try {
    const res = await invoke<any>('instances.list');
    instances.value = res.instances || [];
    state.info && (state.info.instances = res);
  } catch (e: any) { toast(e.message, 'error'); }
  finally { loading.value = false; }
}

async function loadDetail(name: string) {
  loadingDetail.value = true;
  try { detail.value = await invoke('instances.detail', { name }); }
  catch (e: any) { toast(e.message, 'error'); detail.value = null; }
  finally { loadingDetail.value = false; }
}

function open(name: string) { navigate('instances', name); tab.value = 'overview'; }
function back() { navigate('instances', null); detail.value = null; }

watch(() => state.detail, (v) => {
  if (v) loadDetail(v);
  else detail.value = null;
});

async function launch(i: any, world = '', server = '') {
  if (!i || launching.value) return;
  launching.value = true;
  try {
    const res = await invoke<any>('instances.launch', { name: i.name, world, server });
    if (res.ok) { toast('已启动 ' + (i.displayName || i.name), 'ok'); state.info && (state.info.running = true); if (detail.value) detail.value.running = true; }
    else toast(res.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { launching.value = false; }
}
async function stopGame() {
  try { await invoke('instances.stop'); state.info && (state.info.running = false); if (detail.value) detail.value.running = false; toast('已请求结束游戏', 'info'); } catch { /* ignore */ }
}
async function toggleMod(m: any) {
  try {
    detail.value = await invoke('instances.toggleMod', { name: currentName.value, file: m.file, enabled: !m.enabled });
  } catch (e: any) { toast(e.message, 'error'); }
}
async function setCurrent() {
  try {
    await invoke('instances.select', { name: currentName.value });
    state.info && (state.info.selectedInstance = currentName.value);
    // 列表里的「当前」标记同步更新（否则返回列表还是旧实例被标成当前）
    for (const x of instances.value) x.selected = x.name === currentName.value;
    if (state.info?.instances?.instances) for (const x of state.info.instances.instances) x.selected = x.name === currentName.value;
    toast('已设为当前实例', 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}
function openFolder() { invoke('instances.openFolder', { name: currentName.value }).catch(() => {}); }
async function copy(text: string) {
  try { await navigator.clipboard.writeText(text); toast('已复制', 'ok'); } catch { toast('复制失败', 'warn'); }
}

onMounted(async () => {
  if (currentName.value) await loadDetail(currentName.value);
  await loadList();
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; }
.toolbar { display: flex; align-items: center; justify-content: space-between; margin: 16px 0 12px; gap: 12px; }
.search-box { display: flex; align-items: center; gap: 8px; height: 34px; padding: 0 12px; border-radius: 9px; border: 1px solid var(--border); background: var(--surface); width: 320px; max-width: 100%; }
.search-input { border: none; outline: none; background: transparent; color: var(--text); flex: 1; min-width: 0; }
.grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(300px, 1fr)); gap: 12px; }
.inst-card { padding: 14px 16px; cursor: pointer; display: flex; flex-direction: column; gap: 10px; transition: box-shadow var(--dur) var(--ease), border-color var(--dur) var(--ease), transform var(--dur-fast) var(--ease); }
.inst-card:hover { box-shadow: var(--shadow-2); border-color: var(--border-strong); }
.inst-card:active { transform: scale(0.995); }
.inst-card.selected { border-color: color-mix(in srgb, var(--accent) 45%, var(--border)); }
.inst-top { display: flex; align-items: center; gap: 10px; }
.inst-icon { width: 40px; height: 40px; border-radius: 12px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; flex: none; overflow: hidden; }
.inst-icon img { width: 30px; height: 30px; object-fit: contain; display: block; image-rendering: auto; flex: none; }
.inst-icon.big { width: 46px; height: 46px; border-radius: 14px; }
.inst-icon.big img { width: 36px; height: 36px; }
.ver-type-ico { width: 15px; height: 15px; object-fit: contain; vertical-align: -3px; margin-right: 4px; image-rendering: auto; }
.inst-name { font-size: 14px; font-weight: 600; }
.inst-meta { display: flex; justify-content: space-between; }
.inst-actions { display: flex; gap: 6px; }

.detail-head { display: flex; align-items: center; gap: 12px; margin-bottom: 14px; }
.tabs { display: flex; gap: 4px; border-bottom: 1px solid var(--border); margin-bottom: 14px; }
.tab {
  display: inline-flex; align-items: center; gap: 6px; padding: 8px 12px; border: none; background: transparent;
  color: var(--text-3); font-size: 13px; font-weight: 500; cursor: pointer; position: relative;
  transition: color var(--dur) var(--ease);
}
.tab:hover { color: var(--text); }
.tab.active { color: var(--accent-text); }
.tab.active::after { content: ""; position: absolute; left: 8px; right: 8px; bottom: -1px; height: 2px; border-radius: 2px; background: var(--accent); }
.tab-count { font-size: 11px; color: var(--text-3); background: var(--surface-3); border-radius: 999px; padding: 0 6px; }
.info-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(180px, 1fr)); gap: 10px; }
.info-val { font-size: 15px; font-weight: 600; margin-top: 2px; }
.mono { font-family: var(--mono); font-size: 11.5px; color: var(--text-2); }
.path { word-break: break-all; user-select: text; line-height: 1.6; }
.list { display: flex; flex-direction: column; gap: 6px; }
.list-row { display: flex; align-items: center; gap: 10px; padding: 10px 12px; }
.list-title { font-size: 13px; font-weight: 500; }
.tile-icon { width: 34px; height: 34px; border-radius: 10px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; flex: none; }
.tile-icon.world { background: var(--ok-soft); color: var(--ok); }
.tile-icon.server { background: var(--accent-soft); color: var(--accent-text); }
.mod-desc { display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; line-height: 1.55; margin-top: 2px; }
.mod-health { padding: 10px 12px; margin-bottom: 10px; }
.mod-health.warn { border-color: color-mix(in srgb, var(--warn) 45%, var(--border)); background: color-mix(in srgb, var(--warn) 6%, var(--surface)); }
.mod-health.ok-card { border-color: color-mix(in srgb, var(--ok) 35%, var(--border)); }
</style>
