import { reactive } from 'vue';
import { invoke } from './bridge';

export type PageKey =
  | 'home' | 'instances' | 'install' | 'download' | 'tasks'
  | 'seedmap' | 'chunk' | 'projection' | 'settings' | 'more'
  | 'skin' | 'link' | 'bedrock' | 'netease' | 'server' | 'bot' | 'editor' | 'assistant'
  | 'accounts' | 'news';

export interface ToastItem { id: number; text: string; kind: 'info' | 'ok' | 'warn' | 'error'; }

export const state = reactive({
  ready: false,
  info: null as any,
  page: 'home' as PageKey,
  /** 实例详情页当前实例 */
  detail: null as string | null,
  theme: 'light' as 'light' | 'dark' | 'system',
  resolvedTheme: 'light' as 'light' | 'dark',
  settings: null as any,
  accounts: null as any,
  toasts: [] as ToastItem[],
  tasks: { tasks: [] as any[], overall: 0, overallSpeed: 0, hasActive: false },
  running: false,
  runningInstance: null as string | null,
  /** 拖入窗口的投影文件：导航到投影页后由 ProjectionPage 取走并清除 */
  pendingProjection: null as { path?: string; name?: string; base64?: string } | null,
});

let toastSeq = 0;

export function toast(text: string, kind: ToastItem['kind'] = 'info', ms = 3200) {
  const id = ++toastSeq;
  state.toasts.push({ id, text, kind });
  window.setTimeout(() => {
    const i = state.toasts.findIndex((t) => t.id === id);
    if (i >= 0) state.toasts.splice(i, 1);
  }, ms);
}

export function applyTheme(theme: 'light' | 'dark' | 'system') {
  state.theme = theme;
  let resolved: 'light' | 'dark';
  if (theme === 'system') {
    resolved = window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
  } else resolved = theme;
  state.resolvedTheme = resolved;
  document.documentElement.dataset.theme = resolved;
  document.documentElement.style.colorScheme = resolved;
  renderAccent();   // 浅色 / 深色下强调色的 hover、柔和底色、文字色要分别计算
}

window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => {
  if (state.theme === 'system') applyTheme('system');
});

// ---------------- 强调色 / 动效开关 ----------------

type Rgb = [number, number, number];
let accentColor = '#3b82f6';

function parseHex(hex: string | null | undefined): Rgb | null {
  if (!hex) return null;
  let s = hex.trim().replace(/^#/, '');
  if (/^[0-9a-fA-F]{3}$/.test(s)) s = s.split('').map((c) => c + c).join('');
  if (!/^[0-9a-fA-F]{6}$/.test(s)) return null;
  return [parseInt(s.slice(0, 2), 16), parseInt(s.slice(2, 4), 16), parseInt(s.slice(4, 6), 16)];
}
function toHex(c: Rgb): string {
  return '#' + c.map((v) => Math.max(0, Math.min(255, Math.round(v))).toString(16).padStart(2, '0')).join('');
}
function mix(a: Rgb, b: Rgb, t: number): Rgb {
  return [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t];
}
function relLum(c: Rgb): number {
  const f = (v: number) => { const x = v / 255; return x <= 0.03928 ? x / 12.92 : Math.pow((x + 0.055) / 1.055, 2.4); };
  return 0.2126 * f(c[0]) + 0.7152 * f(c[1]) + 0.0722 * f(c[2]);
}
function contrast(a: Rgb, b: Rgb): number {
  const la = relLum(a), lb = relLum(b);
  return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
}

/** 按当前主题把强调色展开成一组 CSS 变量：强调色、悬停色、柔和底色、强调文字色、强调上的文字色。 */
function renderAccent() {
  const accent: Rgb = parseHex(accentColor) ?? [59, 130, 246];
  const dark = state.resolvedTheme === 'dark';
  const surface: Rgb = dark ? [23, 28, 35] : [255, 255, 255];
  const hover = dark ? mix(accent, [255, 255, 255], 0.14) : mix(accent, [0, 0, 0], 0.12);
  const soft = mix(accent, surface, dark ? 0.78 : 0.88);
  // 强调文字：在 surface 上对比度至少 4.5
  let text = accent;
  for (let i = 0; i < 24 && contrast(text, surface) < 4.5; i++) text = dark ? mix(text, [255, 255, 255], 0.12) : mix(text, [0, 0, 0], 0.12);
  // 强调色按钮上的文字：在白与近黑里选对比度更高的一个
  const onAccent: Rgb = contrast(accent, [255, 255, 255]) >= contrast(accent, [15, 23, 32]) ? [255, 255, 255] : [15, 23, 32];
  const style = document.documentElement.style;
  style.setProperty('--accent', toHex(accent));
  style.setProperty('--accent-hover', toHex(hover));
  style.setProperty('--accent-soft', toHex(soft));
  style.setProperty('--accent-text', toHex(text));
  style.setProperty('--text-invert', toHex(onAccent));
  style.setProperty('--ring', `0 0 0 3px rgba(${Math.round(accent[0])}, ${Math.round(accent[1])}, ${Math.round(accent[2])}, 0.3)`);
}

export function applyAccent(color: string | null | undefined) {
  const rgb = parseHex(color);
  accentColor = rgb ? toHex(rgb) : '#3b82f6';
  renderAccent();
}

export function applyAnimations(on: boolean) {
  document.documentElement.classList.toggle('no-anim', !on);
}

export async function initApp() {
  const info = await invoke<any>('app.info');
  state.info = info;
  state.accounts = info.accounts;
  applyTheme((info.theme as any) || 'light');
  applyAccent(info.accent);
  applyAnimations(info.animations !== false);
  state.running = !!info.running;
  state.runningInstance = info.runningInstance || null;
  state.ready = true;
}

// 首次首页数据就绪（启动首帧门控用）：HomePage 第一次 reload 结束（成功或失败）时 resolve，
// App.vue 等它（最多 1.2 秒）再让 C# 显示窗口，这样窗口出现时首页四卡已有真实内容而不是空壳。
let homeReadyResolve: (() => void) | null = null;
export const homeReady: Promise<void> = new Promise<void>((res) => { homeReadyResolve = res; });
export function markHomeReady() {
  if (homeReadyResolve) {
    (window as any).__qcHomeAt = Math.round(performance.now());
    homeReadyResolve(); homeReadyResolve = null;
  }
}

export async function refreshAccounts() {
  state.accounts = await invoke('accounts.list');
  if (state.info) state.info.accounts = state.accounts;
}

export async function updateSettings(patch: Record<string, any>) {
  const res = await invoke<any>('settings.update', patch);
  state.settings = res.settings;
  if (res.info) {
    state.info = res.info;
    state.accounts = res.info.accounts;
    if (patch.theme !== undefined) applyTheme(res.settings.theme);
    if (patch.accentColor !== undefined) applyAccent(res.settings.accentColor);
    if (patch.animations !== undefined) applyAnimations(!!res.settings.animations);
  }
  return res;
}

export function navigate(page: PageKey, detail?: string | null) {
  state.page = page;
  if (detail !== undefined) state.detail = detail;
}

// ---------------- 格式化 ----------------

export function fmtBytes(n: number | null | undefined): string {
  if (n === null || n === undefined || !isFinite(n) || n <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = n;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return (v >= 100 ? v.toFixed(0) : v >= 10 ? v.toFixed(1) : v.toFixed(2)) + ' ' + units[i];
}

export function fmtSpeed(n: number | null | undefined): string {
  if (!n || n <= 0) return '—';
  return fmtBytes(n) + '/s';
}

export function fmtTime(iso: string | null | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return '';
  const now = Date.now();
  const diff = (now - d.getTime()) / 1000;
  if (diff < 60) return '刚刚';
  if (diff < 3600) return Math.floor(diff / 60) + ' 分钟前';
  if (diff < 86400) return Math.floor(diff / 3600) + ' 小时前';
  if (diff < 86400 * 7) return Math.floor(diff / 86400) + ' 天前';
  return d.toLocaleDateString('zh-CN');
}

export function fmtEta(seconds: number | null | undefined): string {
  if (!seconds || seconds <= 0 || !isFinite(seconds)) return '';
  if (seconds < 60) return Math.ceil(seconds) + ' 秒';
  if (seconds < 3600) return Math.ceil(seconds / 60) + ' 分钟';
  return (seconds / 3600).toFixed(1) + ' 小时';
}
