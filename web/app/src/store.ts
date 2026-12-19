import { reactive } from 'vue';
import { invoke } from './bridge';

export type PageKey =
  | 'home' | 'instances' | 'install' | 'download' | 'tasks'
  | 'seedmap' | 'chunk' | 'projection' | 'settings' | 'more'
  | 'skin' | 'link' | 'bedrock' | 'netease' | 'server' | 'bot' | 'editor' | 'assistant';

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
}

window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => {
  if (state.theme === 'system') applyTheme('system');
});

export async function initApp() {
  const info = await invoke<any>('app.info');
  state.info = info;
  state.accounts = info.accounts;
  applyTheme((info.theme as any) || 'light');
  state.running = !!info.running;
  state.runningInstance = info.runningInstance || null;
  state.ready = true;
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
