// QC CDP 辅助脚本：通过 WebView2 的 --remote-debugging-port=9222 驱动前端做验证
// 用法：
//   node qc-cdp.mjs eval "<js 表达式>"
//   node qc-cdp.mjs call <action> '<json payload>'     // 直接调用桥接（带 id，等结果）
//   node qc-cdp.mjs shot <out.png>
//   node qc-cdp.mjs reload [ms]                        // 刷新并收集异常/console.error/警告
//   node qc-cdp.mjs logs [ms]                          // 重新加载后收集日志（不刷新只等）
import fs from 'node:fs';

const PORT = process.env.QC_CDP_PORT || '9222';
const list = await (await fetch(`http://127.0.0.1:${PORT}/json`)).json();
const page = list.find((p) => p.type === 'page' && p.url.includes('breeze.local')) || list.find((p) => p.type === 'page');
if (!page) { console.error('没有找到 page'); process.exit(2); }

const ws = new WebSocket(page.webSocketDebuggerUrl);
let seq = 0;
const pending = new Map();
const events = [];
const logs = [];
ws.addEventListener('message', (ev) => {
  const msg = JSON.parse(ev.data);
  if (msg.id && pending.has(msg.id)) { pending.get(msg.id)(msg); pending.delete(msg.id); return; }
  if (msg.method === 'Runtime.exceptionThrown') {
    const d = msg.params.exceptionDetails;
    logs.push('[exception] ' + (d.exception?.description || d.text) + ' @' + (d.url || '') + ':' + d.lineNumber);
  } else if (msg.method === 'Runtime.consoleAPICalled') {
    const t = msg.params.type;
    if (t === 'error' || t === 'warning') logs.push(`[console.${t}] ` + msg.params.args.map((a) => a.value ?? a.description ?? '').join(' '));
  } else if (msg.method === 'Log.entryAdded') {
    const e = msg.params.entry;
    if (e.level === 'error' || e.level === 'warning') logs.push(`[log.${e.level}] ${e.text} ${e.url || ''}`);
  }
  events.push(msg.method);
});
function send(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = ++seq;
    pending.set(id, (m) => (m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result)));
    ws.send(JSON.stringify({ id, method, params }));
  });
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
await new Promise((resolve, reject) => { ws.addEventListener('open', resolve); ws.addEventListener('error', reject); });
await send('Runtime.enable'); await send('Log.enable'); await send('Page.enable');

async function evaluate(expr, awaitPromise = true) {
  const r = await send('Runtime.evaluate', { expression: expr, awaitPromise, returnByValue: true, userGesture: true });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
  return r.result?.value;
}

const [cmd, ...rest] = process.argv.slice(2);
try {
  if (cmd === 'eval') {
    const v = await evaluate(rest.join(' '));
    console.log(typeof v === 'string' ? v : JSON.stringify(v, null, 2));
  } else if (cmd === 'call') {
    const action = rest[0];
    let payload = {};
    if (rest[1] === '-') payload = JSON.parse(fs.readFileSync(0, 'utf8') || '{}');
    else if (rest[1]) payload = JSON.parse(rest[1]);
    const id = 'cli-' + Date.now() + '-' + Math.floor(Math.random() * 1e6);
    const expr = `new Promise((resolve) => { const prev = window.__breezeResolve; const timer = setTimeout(() => { window.__breezeResolve = prev; resolve({ timeout: true }); }, 120000); window.__breezeResolve = (rid, r) => { if (rid === ${JSON.stringify(id)}) { clearTimeout(timer); window.__breezeResolve = prev; resolve(r); } else if (prev) prev(rid, r); }; window.invokeCSharpAction(${JSON.stringify(JSON.stringify({ id, action, payload }))}); })`;
    const v = await evaluate(expr, true);
    console.log(JSON.stringify(v));
  } else if (cmd === 'shot') {
    const out = rest[0] || 'shot.png';
    const r = await send('Page.captureScreenshot', { format: 'png' });
    fs.writeFileSync(out, Buffer.from(r.data, 'base64'));
    console.log('saved ' + out);
  } else if (cmd === 'reload') {
    const wait = Number(rest[0] || 3500);
    await send('Page.reload', { ignoreCache: true });
    await sleep(wait);
    console.log('reloaded. logs: ' + JSON.stringify(logs, null, 2));
    try { console.log('title=' + await evaluate('document.querySelector(".page-title")?.textContent + " | nav=" + [...document.querySelectorAll(".rail-nav-item,.nav-item")].length')); } catch (e) { console.log(e.message); }
  } else if (cmd === 'click') {
    const x = Number(rest[0]), y = Number(rest[1]), button = rest[2] || 'left';
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button, clickCount: 1 });
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button, clickCount: 1 });
    console.log('clicked ' + x + ',' + y + ' ' + button);
  } else if (cmd === 'drag') {
    const x1 = Number(rest[0]), y1 = Number(rest[1]), x2 = Number(rest[2]), y2 = Number(rest[3]);
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: x1, y: y1 });
    await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: x1, y: y1, button: 'left', clickCount: 1 });
    for (let i = 1; i <= 6; i++) {
      const x = x1 + (x2 - x1) * i / 6, y = y1 + (y2 - y1) * i / 6;
      await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y, button: 'left', buttons: 1 });
      await sleep(30);
    }
    await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: x2, y: y2, button: 'left', clickCount: 1 });
    console.log('dragged ' + x1 + ',' + y1 + ' -> ' + x2 + ',' + y2);
  } else if (cmd === 'move') {
    const x = Number(rest[0]), y = Number(rest[1]);
    await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
    console.log('moved ' + x + ',' + y);
  } else if (cmd === 'key' || cmd === 'keydown' || cmd === 'keyup') {
    const dir = cmd === 'keydown' ? 'down' : cmd === 'keyup' ? 'up' : rest[0];
    const code = cmd === 'key' ? rest[1] : rest[0];
    const key = code === 'Space' ? ' ' : code.startsWith('Key') ? code.slice(3).toLowerCase() : code;
    const vk = code === 'Space' ? 32 : code.startsWith('Key') ? code.charCodeAt(3) : code.startsWith('Shift') ? 16 : 0;
    await send('Input.dispatchKeyEvent', { type: dir === 'down' ? 'rawKeyDown' : 'keyUp', code, key, windowsVirtualKeyCode: vk });
    console.log('key ' + dir + ' ' + code);
  } else if (cmd === 'wheel') {
    const x = Number(rest[0]), y = Number(rest[1]), dy = Number(rest[2] || -120);
    await send('Input.dispatchMouseEvent', { type: 'mouseWheel', x, y, deltaX: 0, deltaY: dy });
    console.log('wheel ' + dy + ' at ' + x + ',' + y);
  } else if (cmd === 'logs') {
    console.log(JSON.stringify(logs, null, 2));
  } else if (cmd === 'console') {
    const expr = rest.join(' ');
    const v = await evaluate(`(async()=>{ try { return {ok:true, v: await (async()=>(${expr}))()}; } catch(e) { return {ok:false, e: String(e && e.stack || e)}; } })()`);
    console.log(JSON.stringify(v, null, 2));
  } else {
    console.error('unknown cmd ' + cmd);
  }
} catch (e) {
  console.error('ERR: ' + (e && e.message || e));
  process.exitCode = 1;
}
await sleep(80);
ws.close();
