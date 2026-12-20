/**
 * WebView 桥接（前端侧）。
 *
 * 固定约定：
 *   · JS → C#：invokeCSharpAction(JSON 字符串)，内容 { id, action, payload }
 *   · C# → JS：InvokeScript 调用 __breezeResolve / __breezeEvent
 *   · 回包：{ ok, data } 或 { ok:false, error }
 */

type Pending = { resolve: (v: any) => void; reject: (e: any) => void; timer?: number };
const pending = new Map<string, Pending>();
const listeners = new Map<string, Set<(payload: any) => void>>();
let seq = 0;

export function onEvent(action: string, fn: (payload: any) => void): () => void {
  let set = listeners.get(action);
  if (!set) { set = new Set(); listeners.set(action, set); }
  set.add(fn);
  return () => set!.delete(fn);
}

export function hasBridge(): boolean {
  return typeof (window as any).chrome?.webview?.postMessage === 'function';
}

export function invoke<T = any>(action: string, payload: any = {}, timeoutMs = 120000): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const id = String(++seq);
    pending.set(id, { resolve, reject });
    try {
      const g: any = window as any;
      if (typeof g.invokeCSharpAction !== 'function')
        throw new Error('不在 WebView 中运行（缺少 invokeCSharpAction）');
      g.invokeCSharpAction(JSON.stringify({ id, action, payload }));
    } catch (e) {
      pending.delete(id);
      reject(e);
      return;
    }
    const timer = window.setTimeout(() => {
      if (pending.delete(id)) reject(new Error('请求超时：' + action));
    }, timeoutMs);
    const entry = pending.get(id);
    if (entry) entry.timer = timer;
  });
}

// ---- C# → JS 的回调入口（由 ExecuteScriptAsync 调用）----

(window as any).__breezeResolve = (id: string | number, result: any) => {
  const key = String(id);
  const p = pending.get(key);
  if (!p) return;
  pending.delete(key);
  if (p.timer) window.clearTimeout(p.timer);
  if (result && result.ok) p.resolve(result.data);
  else p.reject(new Error(result?.error || '未知错误'));
};

(window as any).__breezeEvent = (action: string, payloadJson: string) => {
  let payload: any = payloadJson;
  try { payload = JSON.parse(payloadJson); } catch { /* 保持字符串 */ }
  listeners.get(action)?.forEach((fn) => { try { fn(payload); } catch (e) { console.error(e); } });
  listeners.get('*')?.forEach((fn) => { try { fn({ action, payload }); } catch { /* ignore */ } });
};

// ---- JS → C# 的固定入口 ----

(window as any).invokeCSharpAction = (json: string) => {
  (window as any).chrome.webview.postMessage(json);
};
