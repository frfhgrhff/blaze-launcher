<template>
  <div class="page home">
    <div class="hero">
      <div class="grow">
        <div class="hero-title">{{ greeting }}，{{ accountName }}</div>
        <div class="hero-sub">{{ todayText }} · {{ state.info?.selectedInstance ? '当前实例：' + selectedName : '还没有选择实例' }}</div>
      </div>
      <div class="row wrap" style="gap: 8px">
        <button v-if="state.info?.running" class="btn danger lg" @click="stopGame"><Icon name="stop" :size="15" /> 停止游戏</button>
        <button v-else-if="state.info?.selectedInstance" class="btn primary lg" :disabled="busy" @click="launchInstance(state.info.selectedInstance)">
          <Icon name="play" :size="15" /> 启动 {{ selectedName }}
        </button>
        <button class="btn" @click="reload"><Icon name="refresh" :size="14" :class="{ spin: loading }" /> 刷新</button>
      </div>
    </div>

    <div class="home-grid">
      <!-- 最近游玩 -->
      <section class="card tile">
        <header class="tile-head">
          <div class="tile-icon"><Icon name="clock" :size="17" /></div>
          <div class="grow"><div class="tile-title">最近游玩</div><div class="tiny muted">按最近启动的实例 / 游玩记录</div></div>
          <button class="btn sm ghost" @click="navigate('instances')">全部 <Icon name="chevron-right" :size="13" /></button>
        </header>
        <div v-if="recentRows.length" class="list">
          <button v-for="r in recentRows" :key="r.key" class="row-item" :disabled="busy || state.info?.running" @click="launchInstance(r.name)">
            <span class="inst-badge"><Icon name="cube" :size="16" /></span>
            <span class="grow" style="min-width: 0; text-align: left">
              <span class="row-title ellipsis">{{ r.displayName }}</span>
              <span class="tiny muted ellipsis">{{ r.detail }}</span>
            </span>
            <span class="chip" v-if="r.running">运行中</span>
            <span v-else class="row-go"><Icon name="play" :size="13" /></span>
          </button>
        </div>
        <div v-else class="empty-mini">还没有启动过实例。去「实例库」或「安装版本」开始吧。</div>
      </section>

      <!-- 固定世界 -->
      <section class="card tile">
        <header class="tile-head">
          <div class="tile-icon"><Icon name="globe" :size="17" /></div>
          <div class="grow"><div class="tile-title">固定世界</div><div class="tiny muted">点击 ☆ 固定 / 取消固定，点卡片直接进入存档</div></div>
        </header>
        <div v-if="shownWorlds.length" class="list">
          <button v-for="w in shownWorlds" :key="w.key" class="row-item" :disabled="busy || state.info?.running" @click="launchWorld(w)">
            <span class="world-face" :style="w.icon ? { backgroundImage: `url(${w.icon})` } : texStyle('grass_block', 'side')">
              <img v-if="!w.icon && texUrl('grass_block')" :src="texUrl('grass_block')" alt="" />
            </span>
            <span class="grow" style="min-width: 0; text-align: left">
              <span class="row-title ellipsis">{{ w.name }}</span>
              <span class="tiny muted ellipsis">{{ w.instanceDisplay || w.instance }} · {{ w.gameMode || w.version || '存档' }}</span>
            </span>
            <span class="star" :class="{ on: pinnedWorldKeys.includes(w.key) }" title="固定 / 取消" @click.stop="togglePin('world', w.key)">★</span>
          </button>
        </div>
        <div v-else class="empty-mini">当前实例下没有找到存档。</div>
      </section>

      <!-- 固定服务器 -->
      <section class="card tile">
        <header class="tile-head">
          <div class="tile-icon"><Icon name="server" :size="17" /></div>
          <div class="grow"><div class="tile-title">固定服务器</div><div class="tiny muted">实时在线人数 · 开服 / 无法连接（支持 SRV 解析，每 20 秒刷新）</div></div>
          <button class="btn sm ghost" @click="pingAll"><Icon name="refresh" :size="13" :class="{ spin: pinging }" /> 刷新</button>
        </header>
        <div v-if="shownServers.length" class="list">
          <div v-for="s in shownServers" :key="s.key" class="row-item static" :title="s.motd || s.ip">
            <span class="srv-face" :style="s.icon ? { backgroundImage: `url(${s.icon})` } : texStyle('gold_block', 'top')">
              <img v-if="!s.icon && texUrl('gold_block')" :src="texUrl('gold_block')" alt="" />
              <span class="srv-status-dot" :class="statusOf(s).cls"></span>
            </span>
            <span class="grow" style="min-width: 0; text-align: left">
              <span class="row-title ellipsis">{{ s.name }}</span>
              <span class="tiny muted ellipsis">{{ s.ip }}</span>
              <span class="tiny srv-line">
                <template v-if="statusOf(s).state === 'ok'">
                  <b class="ok-text">开服</b>
                  · 在线 <b class="num">{{ statusOf(s).online }}</b>/{{ statusOf(s).max }} · {{ statusOf(s).latency }} ms
                  <template v-if="statusOf(s).srv"> · SRV → {{ statusOf(s).resolvedHost }}:{{ statusOf(s).resolvedPort }}</template>
                </template>
                <template v-else-if="statusOf(s).state === 'loading'">正在检测…</template>
                <template v-else><b class="off-text">无法连接</b> · {{ statusOf(s).error || '连接失败' }}</template>
              </span>
            </span>
            <span class="star" :class="{ on: pinnedServerKeys.includes(s.key) }" title="固定 / 取消" @click.stop="togglePin('server', s.key)">★</span>
            <button class="btn sm ghost" title="进入这个服务器" :disabled="busy || state.info?.running" @click="launchServer(s)"><Icon name="play" :size="13" /></button>
          </div>
        </div>
        <div v-else class="empty-mini">还没有保存的服务器地址（在游戏「多人游戏」里添加后会出现在这里）。</div>
      </section>

      <!-- 游戏日历 -->
      <section class="card tile">
        <header class="tile-head">
          <div class="tile-icon"><Icon name="tasks" :size="17" /></div>
          <div class="grow"><div class="tile-title">游戏日历</div><div class="tiny muted">{{ calTitle }}</div></div>
          <button class="icon-btn" title="上个月" @click="shiftMonth(-1)"><Icon name="chevron-left" :size="16" /></button>
          <button class="icon-btn" title="下个月" :disabled="monthIsCurrent" @click="shiftMonth(1)"><Icon name="chevron-right" :size="16" /></button>
        </header>
        <div class="cal-week"><span v-for="d in ['一','二','三','四','五','六','日']" :key="d">{{ d }}</span></div>
        <div class="cal-grid">
          <div v-for="c in calendar" :key="c.key" class="cal-cell" :class="{ blank: !c.day, today: c.isToday, played: c.minutes > 0, picked: c.day && selectedDay === c.key }"
               :style="c.minutes > 0 ? { background: heat(c.minutes) } : {}" :title="c.day ? `${c.day}：玩了 ${c.minutes} 分钟` : ''" @click="c.day && (selectedDay = c.key)">
            <span v-if="c.day" class="num">{{ c.day }}</span>
            <span v-if="c.minutes > 0" class="cal-min">{{ c.minutes >= 60 ? (c.minutes / 60).toFixed(1) + 'h' : c.minutes + 'm' }}</span>
          </div>
        </div>
        <div class="cal-foot tiny muted"><span class="cal-dot"></span> 本月已玩 <b>{{ calMonthDays }}</b> 天 · 共 {{ calMonthText }} · 全部记录 {{ totalDays }} 天</div>
        <div v-if="selectedDay" class="cal-detail tiny muted">
          <b>{{ selectedDayLabel }}</b>
          <template v-if="selectedDaySessions.length">：{{ selectedDaySessions.map((s: any) => `${s.instance} ${s.minutes} 分钟`).join(' · ') }}</template>
          <template v-else>：这天没有游玩记录</template>
        </div>
      </section>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, navigate, toast, fmtTime, fmtBytes, markHomeReady } from '../store';

const ov = ref<any>(null);
const loading = ref(false);
const busy = ref(false);
const pinging = ref(false);
const textures = ref<Record<string, any>>({});
const pings = reactive<Record<string, any>>({});
const pinWorlds = ref<string[]>(loadPins('qc.pins.worlds'));
const pinServers = ref<string[]>(loadPins('qc.pins.servers'));

function loadPins(key: string): string[] { try { return JSON.parse(localStorage.getItem(key) || '[]'); } catch { return []; } }
function savePins(key: string, list: string[]) { try { localStorage.setItem(key, JSON.stringify(list)); } catch { /* ignore */ } }
function texUrl(name: string): string { return textures.value[name]?.top || ''; }
function texStyle(name: string, face: string) {
  const url = textures.value[name]?.[face];
  return url ? { backgroundImage: `url(${url})` } : {};
}
function textOf(d: any): string {
  if (!d) return '';
  if (typeof d === 'string') return d;
  if (Array.isArray(d)) return d.map(textOf).join('');
  if (typeof d === 'object') return (d.text || '') + (Array.isArray(d.extra) ? d.extra.map(textOf).join('') : '');
  return String(d);
}

const greeting = computed(() => { const h = new Date().getHours(); return h < 5 ? '夜深了' : h < 11 ? '早上好' : h < 13 ? '中午好' : h < 18 ? '下午好' : '晚上好'; });
const today = new Date();
const todayText = `${today.getFullYear()}年${today.getMonth() + 1}月${today.getDate()}日 星期${['日','一','二','三','四','五','六'][today.getDay()]}`;
const accountName = computed(() => { const a = (state.accounts?.accounts || []).find((x: any) => x.id === state.accounts?.currentId); return a?.name || '未登录'; });
const selectedName = computed(() => {
  const s = state.info?.instances?.instances?.find((x: any) => x.name === state.info?.selectedInstance);
  return s?.displayName || state.info?.selectedInstance || '';
});

const recentRows = computed(() => {
  const insts = ov.value?.instances || [];
  // 优先使用真实游玩记录（PlayLog.Sessions：日期 + 实例 + 分钟数）；没有记录再退回最近修改的实例
  const sessions: any[] = [...(ov.value?.playSessions || [])].filter((s) => s && s.instance && s.day);
  if (sessions.length) {
    sessions.sort((a, b) => String(b.day).localeCompare(String(a.day)));
    const byInst = new Map<string, { day: string; minutes: number }>();
    for (const s of sessions) {
      const cur = byInst.get(s.instance);
      if (!cur) byInst.set(s.instance, { day: s.day, minutes: Number(s.minutes) || 0 });
      else cur.minutes += Number(s.minutes) || 0;
    }
    const rows: any[] = [];
    for (const [name, v] of [...byInst.entries()].sort((a, b) => String(b[1].day).localeCompare(String(a[1].day))).slice(0, 5)) {
      const info = insts.find((i: any) => i.name === name);
      if (!info) continue; // 只显示仍存在的实例（已删除 / 测试用的实例记录不再出现在最近游玩里）
      rows.push({
        key: name, name,
        displayName: info?.displayName || name,
        detail: `上次游玩 ${v.day} · 记录时长 ${v.minutes >= 60 ? (v.minutes / 60).toFixed(1) + ' 小时' : v.minutes + ' 分钟'}${info?.versionId ? ' · ' + info.versionId : ''}`,
        running: !!info?.running,
      });
    }
    if (rows.length) return rows;
  }
  return insts.slice(0, 5).map((i: any) => ({
    key: i.name, name: i.name, displayName: i.displayName || i.name,
    detail: `${i.versionId || ''}${i.loaders?.length ? ' · ' + i.loaders.join(' / ') : ''}${i.lastModified ? ' · ' + fmtTime(i.lastModified) : ''}`,
    running: i.running,
  }));
});

const allWorlds = computed(() => (ov.value?.allWorlds || []).map((w: any) => ({ ...w, key: `${w.instance}|${w.folder}` })));
const pinnedWorldKeys = computed(() => pinWorlds.value.filter((k) => allWorlds.value.some((w: any) => w.key === k)));
const shownWorlds = computed(() => pinnedWorldKeys.value.length
  ? allWorlds.value.filter((w: any) => pinnedWorldKeys.value.includes(w.key))
  : allWorlds.value.slice(0, 4));

const allServers = computed(() => {
  const seen = new Set<string>();
  const out: any[] = [];
  for (const s of (ov.value?.savedServersAll || [])) {
    const key = `${s.instance}|${s.ip}`;
    if (seen.has(key)) continue; seen.add(key); out.push({ ...s, key });
  }
  // 本机用启动器创建的服务器也纳入「固定服务器」：开服时 SLP 同样能读到在线人数 / 版本 / 延迟
  for (const ls of (ov.value?.localServers || [])) {
    const leaf = String(ls.dir || '').replace(/[\\/]+$/, '').split(/[\\/]/).pop() || 'server';
    out.push({
      key: `local|${ls.dir}`, instance: ov.value?.selectedInstanceName || '', instanceDisplay: '本地服务器',
      name: `本地 · ${leaf}（${ls.type || ''}${ls.mcVersion ? ' ' + ls.mcVersion : ''}）`, ip: `127.0.0.1:${ls.port || 25565}`,
      icon: '', local: true, running: !!ls.running,
    });
  }
  return out;
});
const pinnedServerKeys = computed(() => pinServers.value.filter((k) => allServers.value.some((s: any) => s.key === k)));
const shownServers = computed(() => pinnedServerKeys.value.length
  ? allServers.value.filter((s: any) => pinnedServerKeys.value.includes(s.key))
  : allServers.value.slice(0, 4));

function togglePin(kind: 'world' | 'server', key: string) {
  if (kind === 'world') {
    const cur = [...pinWorlds.value];
    const i = cur.indexOf(key);
    if (i >= 0) cur.splice(i, 1); else cur.push(key);
    pinWorlds.value = cur; savePins('qc.pins.worlds', cur);
  } else {
    const cur = [...pinServers.value];
    const i = cur.indexOf(key);
    if (i >= 0) cur.splice(i, 1); else cur.push(key);
    pinServers.value = cur; savePins('qc.pins.servers', cur);
  }
}
function statusOf(s: any) {
  const p = pings[s.ip];
  if (!p) return { state: 'loading', cls: 'unknown' };
  // 连接失败 ≠ 关服：只说「无法连接」并附上原因（超时 / 域名解析失败 / 被拒绝 …），不做武断判断
  if (!p.ok) return { state: 'fail', cls: 'off', error: p.error || '连接失败' };
  // 能完成 SLP 握手就说明服务器在线；online 为 0 只表示此刻没人，不代表关服
  return {
    state: 'ok', cls: 'on', online: p.online ?? 0, max: p.max ?? 0, latency: p.latencyMs ?? 0, version: p.version, motd: p.motd,
    srv: !!p.srv, resolvedHost: p.resolvedHost || '', resolvedPort: p.resolvedPort ?? 0,
  };
}
let pingTimer = 0;
async function pingAll() {
  if (pinging.value) return;
  const list = shownServers.value;
  if (!list.length) return;
  pinging.value = true;
  await Promise.all(list.map(async (s: any) => {
    try { pings[s.ip] = await invoke<any>('servers.ping', { address: s.ip }, 12000); }
    catch (e: any) { pings[s.ip] = { ok: false, error: e.message }; }
  }));
  pinging.value = false;
}

// ---------------- 游戏日历（真实 PlayLog） ----------------
const monthStart = ref(new Date(today.getFullYear(), today.getMonth(), 1));
const selectedDay = ref<string>(String(ov.value?.today || ''));
watch(() => ov.value?.today, (d) => { if (d && !selectedDay.value) selectedDay.value = String(d); });
const selectedDayLabel = computed(() => {
  if (!selectedDay.value) return '';
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(selectedDay.value);
  return m ? `${Number(m[2])} 月 ${Number(m[3])} 日` : selectedDay.value;
});
const selectedDaySessions = computed(() => {
  const list: any[] = (ov.value?.playSessions || []).filter((s: any) => s && s.day === selectedDay.value);
  const by: Record<string, number> = {};
  for (const s of list) by[s.instance] = (by[s.instance] || 0) + (Number(s.minutes) || 0);
  return Object.entries(by).map(([instance, minutes]) => ({ instance, minutes })).sort((a, b) => b.minutes - a.minutes);
});
const monthIsCurrent = computed(() => monthStart.value.getFullYear() === today.getFullYear() && monthStart.value.getMonth() === today.getMonth());
function shiftMonth(delta: number) {
  const t = new Date(monthStart.value.getFullYear(), monthStart.value.getMonth() + delta, 1);
  if (t > new Date(today.getFullYear(), today.getMonth(), 1)) return;
  monthStart.value = t;
}
const calTitle = computed(() => `${monthStart.value.getFullYear()}年${monthStart.value.getMonth() + 1}月 · 玩了 ${calMonthDays.value} 天 · 共 ${calMonthText.value}`);
const calendar = computed(() => {
  const y = monthStart.value.getFullYear(), m = monthStart.value.getMonth();
  const first = new Date(y, m, 1);
  const offset = (first.getDay() + 6) % 7; // 周一开头
  const daysInMonth = new Date(y, m + 1, 0).getDate();
  const days = ov.value?.playDays || {};
  const cells: any[] = [];
  for (let i = 0; i < offset; i++) cells.push({ key: 'b' + i, day: 0 });
  for (let d = 1; d <= daysInMonth; d++) {
    const dateStr = `${y}-${String(m + 1).padStart(2, '0')}-${String(d).padStart(2, '0')}`;
    cells.push({ key: dateStr, day: d, minutes: Number(days[dateStr] || 0), isToday: dateStr === ov.value?.today });
  }
  while (cells.length % 7 !== 0) cells.push({ key: 'a' + cells.length, day: 0 });
  return cells;
});
const monthMinutes = computed(() => (calendar.value as any[]).reduce((s, c) => s + (c.minutes || 0), 0));
const calMonthDays = computed(() => (calendar.value as any[]).filter((c) => c.minutes > 0).length);
const calMonthText = computed(() => { const m = monthMinutes.value; return m >= 60 ? `${(m / 60).toFixed(1)} 小时` : `${m} 分钟`; });
const totalDays = computed(() => Object.keys(ov.value?.playDays || {}).length);
function heat(min: number): string {
  const t = Math.min(1, Math.log10(1 + min) / Math.log10(1 + 240));
  return `color-mix(in srgb, var(--accent) ${Math.round(16 + t * 60)}%, transparent)`;
}

async function reload() {
  loading.value = true;
  try {
    ov.value = await invoke('home.overview');
    if (state.accounts && ov.value.accounts) state.accounts = ov.value.accounts;
  } catch (e: any) { toast(e.message, 'error'); }
  finally { loading.value = false; markHomeReady(); }
  pingAll();
}

async function launchInstance(name: string) {
  if (!name || busy.value) return;
  busy.value = true;
  try {
    const res = await invoke<any>('instances.launch', { name, world: '', server: '' }, 120000);
    if (res?.ok) { toast('已启动 ' + name, 'ok'); if (state.info) state.info.running = true; await reload(); }
    else toast(res?.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; }
}
function launchWorld(w: any) { launchInstanceWith(w.instance, w.folder, ''); }
function launchServer(s: any) { launchInstanceWith(s.instance, '', s.ip); }
async function launchInstanceWith(name: string, world: string, server: string) {
  if (!name || busy.value) return;
  busy.value = true;
  try {
    const res = await invoke<any>('instances.launch', { name, world, server }, 120000);
    if (res?.ok) { toast('已启动 ' + name, 'ok'); if (state.info) state.info.running = true; await reload(); }
    else toast(res?.error || '启动失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { busy.value = false; }
}
async function stopGame() {
  try { await invoke('instances.stop'); if (state.info) state.info.running = false; toast('已请求结束游戏', 'info'); await reload(); }
  catch (e: any) { toast(e.message, 'error'); }
}

onMounted(async () => {
  // 官方方块贴图（来自本地客户端 jar / 官方资源缓存）
  invoke<any>('seedmap.textures', { instance: state.info?.selectedInstance || '' }, 30000).then((r) => {
    if (!r?.ok) return;
    const map: Record<string, any> = {};
    for (const t of (r.textures || [])) map[String(t.name).replace(/^minecraft:/, '')] = t;
    textures.value = map;
  }).catch(() => {});
  await reload();
  pingTimer = window.setInterval(() => { if (document.visibilityState === 'visible') pingAll(); }, 20000);
});
onUnmounted(() => window.clearInterval(pingTimer));
</script>

<style scoped>
.hero { display: flex; align-items: center; gap: 16px; padding: 4px 2px 18px; flex-wrap: wrap; }
.hero-title { font-size: 27px; font-weight: 700; letter-spacing: -0.01em; }
.hero-sub { font-size: 13px; color: var(--text-3); margin-top: 4px; }
.home-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px; }
@media (max-width: 1040px) { .home-grid { grid-template-columns: 1fr; } }
.tile { padding: 16px 18px; min-height: 280px; display: flex; flex-direction: column; border-radius: 16px; }
.tile-head { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; }
.tile-icon { width: 36px; height: 36px; border-radius: 11px; background: var(--surface-3); color: var(--text-2); display: inline-flex; align-items: center; justify-content: center; overflow: hidden; flex: none; background-size: cover; image-rendering: pixelated; }\n.tile-icon.iso { background: transparent; }\n.tile-icon.iso img { width: 38px; height: 38px; object-fit: contain; image-rendering: auto; }
.tile-icon img, .world-face img, .srv-face img { width: 100%; height: 100%; object-fit: cover; image-rendering: pixelated; pointer-events: none; }
.tile-title { font-size: 14.5px; font-weight: 650; }
.list { display: flex; flex-direction: column; gap: 4px; flex: 1; }
.row-item { display: flex; align-items: center; gap: 10px; width: 100%; padding: 8px 8px; border: none; border-radius: 11px; background: transparent; color: var(--text); cursor: pointer; text-align: left; transition: background var(--dur) var(--ease); }
.row-item:hover:not(:disabled) { background: var(--surface-2); }
.row-item:disabled { opacity: .55; cursor: not-allowed; }
.row-item.static { cursor: default; }
.row-title { display: block; font-size: 13px; font-weight: 550; }
.inst-badge { width: 34px; height: 34px; border-radius: 10px; background: var(--accent-soft); color: var(--accent-text); display: inline-flex; align-items: center; justify-content: center; flex: none; }
.world-face, .srv-face { width: 34px; height: 34px; border-radius: 9px; background: var(--surface-3); flex: none; overflow: hidden; image-rendering: pixelated; background-size: cover; background-position: center; position: relative; }
.srv-status-dot { position: absolute; right: -2px; bottom: -2px; width: 11px; height: 11px; border-radius: 50%; border: 2px solid var(--surface); background: var(--text-3); }
.srv-status-dot.on { background: #22c55e; }
.srv-status-dot.off { background: #9ca3af; }
.srv-face { overflow: visible; }
.srv-face img { border-radius: 9px; }
.row-go { width: 26px; height: 26px; border-radius: 8px; display: inline-flex; align-items: center; justify-content: center; color: var(--accent-text); background: var(--accent-soft); }
.star { flex: none; width: 26px; height: 26px; border-radius: 8px; display: inline-flex; align-items: center; justify-content: center; color: var(--text-3); cursor: pointer; font-size: 15px; line-height: 1; transition: transform 140ms var(--ease), color 140ms var(--ease); }
.star:hover { transform: scale(1.18); color: #f0a020; }
.star.on { color: #f0a020; }
.srv-line { display: block; color: var(--text-3); margin-top: 1px; }
.ok-text { color: #16a34a; }
.off-text { color: var(--text-3); }
.empty-mini { flex: 1; display: flex; align-items: center; justify-content: center; text-align: center; color: var(--text-3); font-size: 12.5px; padding: 18px; }
.cal-week { display: grid; grid-template-columns: repeat(7, 1fr); gap: 4px; font-size: 11px; color: var(--text-3); text-align: center; margin-bottom: 4px; }
.cal-grid { display: grid; grid-template-columns: repeat(7, 1fr); gap: 4px; flex: 1; }
.cal-cell { position: relative; min-height: 38px; border-radius: 9px; background: var(--surface-2); display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 1px; font-size: 12px; color: var(--text-2); border: 1px solid transparent; }
.cal-cell.blank { background: transparent; }
.cal-cell.today { border-color: var(--accent); color: var(--accent-text); font-weight: 700; }
.cal-cell.picked { outline: 2px solid var(--accent); outline-offset: -2px; }
.cal-cell { cursor: pointer; }
.cal-detail { margin-top: 5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.cal-cell.played { color: var(--text); font-weight: 600; }
.cal-min { font-size: 9.5px; line-height: 1; color: var(--accent-text); font-weight: 600; }
.cal-foot { margin-top: 10px; display: flex; align-items: center; gap: 6px; }
.cal-dot { width: 8px; height: 8px; border-radius: 50%; background: var(--accent); display: inline-block; }
</style>
