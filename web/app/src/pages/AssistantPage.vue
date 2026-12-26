<template>
  <div class="page assistant">
    <div class="head">
      <div>
        <div class="page-title">Breez Agent</div>
        <div class="page-sub">启动器内置的助手：能直接执行本地动作（装版本 / 装模组 / 补前置 / 启动游戏 / 检查 Java…），也能用大模型对话</div>
      </div>
      <div class="row" style="gap: 8px; align-items: center">
        <span class="chip" :class="st.configured ? 'ok' : (st.localMode ? 'accent' : 'warn')">{{ st.providerName || '—' }}<template v-if="st.configured && st.model"> · {{ st.model }}</template></span>
        <button class="btn sm" :disabled="!st.messages?.length || busy" @click="clear"><Icon name="trash" :size="13" /> 清空对话</button>
      </div>
    </div>

    <div v-if="st.localMode" class="card info-card">
      <Icon name="info" :size="16" />
      <div class="grow">
        <div style="font-weight: 600; font-size: 13px">本地指令模式：不联网、不调用大模型</div>
        <div class="tiny muted" style="margin-top: 4px; line-height: 1.7">直接说「装个 sodium」「补 Fabric API」「装个 1.21.4 fabric」「启动游戏」「检查 Java」「该分多少内存」「清理缓存」即可真实执行。想闲聊请到「设置 → Breez Agent」换一个模型提供方。</div>
      </div>
      <button class="btn" @click="navigate('settings')"><Icon name="settings" :size="14" /> 去设置</button>
    </div>
    <div v-else-if="!st.configured" class="card warn-card">
      <Icon name="alert" :size="16" />
      <div class="grow">
        <div style="font-weight: 600; font-size: 13px">当前模型提供方「{{ st.providerName }}」还没有配置好</div>
        <div class="tiny muted" style="margin-top: 4px; line-height: 1.7">{{ st.hint || '需要到设置里填写 API Key（或换成本地 / 免费提供方）。' }}</div>
      </div>
      <button class="btn primary" @click="navigate('settings')"><Icon name="settings" :size="14" /> 去设置</button>
    </div>

    <div class="card chat">
      <div ref="scroller" class="messages">
        <div v-if="!messages.length" class="chat-empty">
          <div class="empty-icon"><Icon name="sparkles" :size="20" /></div>
          <div class="empty-title">有什么可以帮你？</div>
          <div class="tiny muted">{{ st.localMode ? '本地指令模式：说说你想让启动器做什么。' : '可以直接让启动器做事（装版本 / 装模组 / 启动游戏 / 检查 Java…），也可以问启动器怎么用、某个报错是什么意思、帮我写一段启动参数等。' }}</div>
          <div class="row wrap" style="gap: 6px; justify-content: center; margin-top: 8px">
            <button v-for="q in shownSuggestions" :key="q" class="btn sm" @click="sendText(q)">{{ q }}</button>
          </div>
        </div>
        <div v-for="(m, i) in messages" :key="i" class="msg" :class="m.role">
          <div class="bubble">
            <div v-if="m.role === 'action'" class="tiny muted" style="margin-bottom: 4px"><Icon name="check" :size="12" /> 本地动作{{ m.badge ? ' · ' + m.badge : '' }}</div>
            <div class="msg-text">{{ m.text }}</div>
          </div>
        </div>
        <div v-if="busy" class="msg assistant"><div class="bubble"><span class="muted"><Icon name="refresh" :size="13" class="spin" /> {{ st.localMode ? '正在执行…' : '正在思考 / 执行…' }}</span></div></div>
        <div v-if="lastError" class="msg assistant"><div class="bubble" style="border-color: var(--danger); color: var(--danger)">{{ lastError }}</div></div>
      </div>

      <div class="composer">
        <textarea ref="input" v-model="draft" class="input composer-input" rows="2" :disabled="busy" placeholder="输入问题，Enter 发送，Shift+Enter 换行" @keydown="onKey"></textarea>
        <button class="btn primary" :disabled="busy || !draft.trim()" @click="send"><Icon name="arrowRight" :size="15" /> 发送</button>
      </div>
      <div class="tiny muted" style="margin-top: 6px">对话记录保存在数据目录的 assistant/sessions.json（与旧界面的 Breez Agent共用同一份会话）。本地动作会真实修改实例 / 设置等启动器数据；AI 生成的回答请自行核实重要内容。</div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke, onEvent } from '../bridge';
import { state, navigate, toast } from '../store';

const st = ref<any>({ configured: false, providerName: '', model: '', messages: [] });
const draft = ref('');
const busy = ref(false);
const lastError = ref('');
const scroller = ref<HTMLElement | null>(null);
const input = ref<HTMLTextAreaElement | null>(null);
const suggestions = ['种子地图怎么用？', '区块编辑会修改我的存档吗？', 'Fabric 启动失败一般是什么原因？'];
const actionSuggestions = ['检查 Java', '该分多少内存', '补 Fabric API', '装个 sodium', '清理缓存', '启动游戏'];

const shownSuggestions = computed(() => (st.value.localMode || !st.value.configured ? actionSuggestions : suggestions));

const messages = computed(() => st.value.messages || []);

function scrollToEnd() { nextTick(() => { const el = scroller.value; if (el) el.scrollTop = el.scrollHeight; }); }

async function reload() {
  try { const res = await invoke<any>('assistant.info'); if (res?.ok) st.value = res; scrollToEnd(); }
  catch (e: any) { lastError.value = e.message; }
}

async function send() {
  const text = draft.value.trim();
  if (!text || busy.value) return;
  draft.value = '';
  lastError.value = '';
  // 先在界面上显示用户这条消息（后端也会把它写入会话）
  st.value.messages = [...messages.value, { role: 'user', text, at: new Date().toISOString() }];
  busy.value = true; scrollToEnd();
  try {
    // 本地动作可能包含下载 / 安装 / 启动游戏，耗时较长：给足 10 分钟
    const res = await invoke<any>('assistant.send', { text }, 600000);
    if (res?.info) st.value = res.info; else await reload();
    if (!res?.ok) lastError.value = res?.error || '发送失败';
  } catch (e: any) { lastError.value = e.message; await reload(); }
  finally { busy.value = false; scrollToEnd(); input.value?.focus(); }
}
function sendText(t: string) { draft.value = t; send(); }

async function clear() {
  try { const res = await invoke<any>('assistant.clear'); if (res?.ok) st.value = res; lastError.value = ''; }
  catch (e: any) { toast(e.message, 'error'); }
}
function onKey(e: KeyboardEvent) {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send(); }
}

let timer = 0;
let offNav: (() => void) | null = null;
let offAct: (() => void) | null = null;
onMounted(() => {
  reload();
  timer = window.setInterval(() => { if (!busy.value) reload(); }, 8000);
  // 本地动作（AssistantActions）会请求切到某个页面（例如装好版本后切到实例库）
  offNav = onEvent('assistant.navigate', (p: any) => { if (p?.page) navigate(p.page); });
  offAct = onEvent('assistant.action', () => { /* 动作完成后 reload 在 send 的返回里已经做了 */ });
});
onUnmounted(() => { window.clearInterval(timer); offNav?.(); offAct?.(); });
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; flex-wrap: wrap; }
.warn-card { display: flex; align-items: center; gap: 12px; padding: 14px 16px; margin-bottom: 12px; border-color: color-mix(in srgb, var(--warn) 45%, var(--border)); color: var(--warn); }
.warn-card .tiny { color: var(--text-2); }
.info-card { display: flex; align-items: center; gap: 12px; padding: 14px 16px; margin-bottom: 12px; border-color: color-mix(in srgb, var(--accent) 40%, var(--border)); color: var(--accent-text); }
.info-card .tiny { color: var(--text-2); }
.chat { padding: 14px 16px; display: flex; flex-direction: column; }
.messages { height: calc(100vh - 330px); min-height: 260px; overflow-y: auto; display: flex; flex-direction: column; gap: 10px; padding: 4px 4px 10px; }
.chat-empty { margin: auto; text-align: center; display: flex; flex-direction: column; align-items: center; gap: 8px; max-width: 480px; padding: 20px; }
.msg { display: flex; }
.msg.user { justify-content: flex-end; }
.bubble { max-width: 78%; padding: 9px 12px; border-radius: 12px; font-size: 13px; line-height: 1.7; background: var(--surface-2); border: 1px solid var(--border); color: var(--text); }
.msg.user .bubble { background: var(--accent); border-color: transparent; color: #fff; }
.msg.action .bubble { background: var(--surface-3); }
.msg-text { white-space: pre-wrap; word-break: break-word; user-select: text; }
.composer { display: flex; gap: 8px; align-items: flex-end; margin-top: 8px; }
.composer-input { flex: 1; resize: none; height: 58px; font-size: 13px; line-height: 1.6; padding: 9px 12px; }
</style>
