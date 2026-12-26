<template>
  <div class="page accounts">
    <div class="head">
      <div>
        <div class="page-title">账号管理</div>
        <div class="page-sub">头像下名字，名字下正版 / 离线属性 · 最近使用的账号排最上面</div>
      </div>
      <button class="btn" @click="reload"><Icon name="refresh" :size="14" /> 刷新</button>
    </div>

    <div v-if="!sorted.length" class="empty card">
      <div class="empty-icon"><Icon name="users" :size="20" /></div>
      <div class="empty-title">还没有账号</div>
      <div class="tiny">先在下面添加一个离线账号，或用微软正版设备码登录。</div>
    </div>

    <div v-else class="deck" aria-label="账号卡牌">
      <button v-for="(a, i) in sorted" :key="a.id" class="account-card" :class="{ current: a.id === currentAccountId, microsoft: a.type === 'microsoft' }"
              :style="{ '--i': i, transform: `translateY(${(i % 3) * 14}px) rotate(${((i % 3) - 1) * 0.7}deg)` }"
              :title="'使用 ' + a.name + '（' + (a.typeName || a.type) + '）'" @click="selectAccount(a)">
        <span class="card-mark" v-if="a.id === currentAccountId"><Icon name="check" :size="12" /> 当前</span>
        <span class="avatar big" :class="a.type" :style="faceStyle(a)">{{ (a.name || '?').slice(0, 1).toUpperCase() }}</span>
        <span class="card-name ellipsis">{{ a.name }}</span>
        <span class="card-kind">
          <span class="chip" :class="a.type === 'microsoft' ? 'accent' : ''">{{ a.type === 'microsoft' ? '微软正版' : '离线账号' }}</span>
          <span v-if="a.isExpired" class="chip warn">令牌过期</span>
        </span>
        <span class="card-detail tiny muted">{{ a.type === 'microsoft' ? (a.isExpired ? '需要重新登录' : '正版登录 · 皮肤 / Cape 可用') : '离线登录 · 仅本地名字' }}</span>
        <span class="card-uuid tiny muted mono ellipsis" :title="a.uuid">{{ a.uuid }}</span>
        <button class="btn sm ghost card-del" title="移除这个账号" @click.stop="removeAccount(a)"><Icon name="trash" :size="13" /> 移除</button>
      </button>
    </div>

    <div class="grid">
      <div class="card panel">
        <div class="section-title"><Icon name="user" :size="15" /> 添加离线账号</div>
        <div class="tiny muted" style="margin: 6px 0 10px">离线账号只用本机名字进入游戏（单机 / 离线服务器），不需要网络。</div>
        <div class="row">
          <input v-model="offlineName" class="input grow" maxlength="16" placeholder="游戏名字（1~16 个字符）" @keyup.enter="addOffline" />
          <button class="btn primary" @click="addOffline"><Icon name="plus" :size="14" /> 添加</button>
        </div>
      </div>

      <div class="card panel">
        <div class="section-title"><Icon name="key" :size="15" /> 微软正版登录（设备码）</div>
        <template v-if="!loginCode">
          <div class="tiny muted" style="margin: 6px 0 10px; line-height: 1.7">
            <template v-if="microsoftClientId">点「开始登录」后复制设备码，在浏览器打开微软页面输入即可；完成后本页会自动出现正版账号卡牌。</template>
            <template v-else>使用内置公共客户端（设备码流程，不需要自己申请客户端 ID）。如果登录失败，可在「设置 → 账号与密钥」填写自己的 Azure 客户端 ID。</template>
          </div>
          <div class="row">
            <button class="btn primary" :disabled="loginBusy" @click="startLogin"><Icon name="key" :size="14" /> {{ loginBusy ? '正在获取设备码…' : '开始登录' }}</button>
            <button v-if="!microsoftClientId" class="btn sm" @click="navigate('settings')">去设置</button>
          </div>
        </template>
        <template v-else>
          <div class="code-box">
            <div class="tiny muted">在浏览器打开 <a class="link" @click="openUrl(loginUri)">{{ loginUri }}</a> 并输入：</div>
            <div class="code">{{ loginCode }}</div>
            <div class="row wrap" style="margin-top: 10px; gap: 8px">
              <button class="btn sm" @click="copy(loginCode)"><Icon name="copy" :size="14" /> 复制代码</button>
              <button class="btn sm primary" @click="openUrl(loginUri)"><Icon name="external" :size="14" /> 打开微软登录页</button>
              <button class="btn sm ghost" @click="cancelLogin">取消</button>
            </div>
            <div class="tiny muted" style="margin-top: 8px">等待你在浏览器里完成授权…（完成后这里会自动更新）</div>
          </div>
        </template>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke, onEvent } from '../bridge';
import { state, navigate, toast, refreshAccounts } from '../store';

const offlineName = ref('');
const loginCode = ref('');
const loginUri = ref('');
const loginBusy = ref(false);

const accounts = computed(() => state.accounts?.accounts || []);
const currentAccountId = computed(() => state.accounts?.currentId);
const microsoftClientId = computed(() => state.accounts?.microsoftClientId || 'c7104738-eff0-4fc9-a4ad-59e2c72ec691');
const sorted = computed(() => {
  const list = [...accounts.value];
  list.sort((a: any, b: any) => {
    // 最近使用的排最上面：先看本机记录的使用时间（选择账号时写入），当前账号永远优先；
    // 没有记录时保持后端返回顺序，再按 lastUsedAt（若有）降序。
    if (a.id === currentAccountId.value) return -1;
    if (b.id === currentAccountId.value) return 1;
    const ta = Date.parse(a.lastUsedAt || '') || usedAt.value[a.id] || 0;
    const tb = Date.parse(b.lastUsedAt || '') || usedAt.value[b.id] || 0;
    return tb - ta;
  });
  return list;
});
const usedAt = ref<Record<string, number>>(loadUsed());
function loadUsed(): Record<string, number> { try { return JSON.parse(localStorage.getItem('qc.account.lastUsed') || '{}'); } catch { return {}; } }
function markUsed(id: string) {
  const now = Date.now(); const next = { ...usedAt.value, [id]: now };
  usedAt.value = next; try { localStorage.setItem('qc.account.lastUsed', JSON.stringify(next)); } catch { /* ignore */ }
}

function faceStyle(a: any) {
  const url = a?.skinUrl;
  if (!url) return {};
  return {
    backgroundImage: `url("${url}")`,
    backgroundSize: '800% 800%',
    backgroundPosition: '-14.2857% -14.2857%',
    backgroundRepeat: 'no-repeat',
    color: 'transparent',
  };
}
async function reload() {
  try { await refreshAccounts(); } catch (e: any) { toast(e.message, 'error'); }
}
async function selectAccount(a: any) {
  try { state.accounts = await invoke('accounts.select', { id: a.id }); markUsed(a.id); toast('已切换到 ' + a.name, 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function removeAccount(a: any) {
  if (!window.confirm(`确定移除账号「${a.name}」吗？`)) return;
  try { state.accounts = await invoke('accounts.remove', { id: a.id }); toast('已移除 ' + a.name, 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function addOffline() {
  const name = offlineName.value.trim();
  if (!name) { toast('请输入游戏名字', 'info'); return; }
  try {
    state.accounts = await invoke('accounts.addOffline', { name });
    markUsed(state.accounts?.currentId || state.accounts?.current?.id || '');
    offlineName.value = '';
    toast('已添加离线账号 ' + name, 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}
async function startLogin() {
  if (loginBusy.value) return;
  loginBusy.value = true;
  try {
    const info = await invoke<any>('auth.start');
    loginCode.value = info.userCode; loginUri.value = info.verificationUri;
    await copy(info.userCode);
    toast('已复制登录代码，请在浏览器里输入', 'info', 5000);
  } catch (e: any) { toast(e.message, 'error', 6000); }
  finally { loginBusy.value = false; }
}
function cancelLogin() { loginCode.value = ''; loginUri.value = ''; invoke('auth.cancel').catch(() => {}); }
function openUrl(url: string) { if (url) invoke('app.openUrl', { url }).catch(() => {}); }
async function copy(text: string) {
  try { await navigator.clipboard.writeText(text); return; } catch { /* fallback */ }
  try {
    const ta = document.createElement('textarea'); ta.value = text; ta.setAttribute('readonly', '');
    ta.style.cssText = 'position:fixed;left:-9999px;top:0;opacity:0'; document.body.appendChild(ta); ta.select(); document.execCommand('copy'); document.body.removeChild(ta);
  } catch { /* ignore */ }
}

let offDone: (() => void) | null = null;
let offFail: (() => void) | null = null;
onMounted(async () => {
  offDone = onEvent('auth.done', async (payload) => {
    state.accounts = payload; loginCode.value = ''; loginUri.value = '';
    toast('微软账号登录成功', 'ok');
  });
  offFail = onEvent('auth.failed', (payload) => {
    loginCode.value = ''; loginUri.value = '';
    toast('登录失败：' + (payload?.error || '未知错误'), 'error', 6000);
  });
  await reload();
});
onUnmounted(() => { offDone?.(); offFail?.(); });
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 16px; }
.deck { display: flex; flex-wrap: wrap; gap: 18px 20px; padding: 8px 4px 20px; align-items: flex-start; }
.account-card {
  position: relative; width: 206px; padding: 18px 16px 12px; border-radius: 18px; border: 1px solid var(--border);
  background: var(--surface); color: var(--text); box-shadow: var(--shadow-2); cursor: pointer; text-align: center;
  display: flex; flex-direction: column; align-items: center; gap: 6px;
  transition: transform 220ms var(--ease), box-shadow 220ms var(--ease), border-color 180ms var(--ease);
  transform-origin: 50% 80%;
}
.account-card:hover { box-shadow: var(--shadow-3); border-color: var(--border-strong); z-index: 2; }
.account-card.current { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft), var(--shadow-2); }
.account-card.microsoft { background: linear-gradient(180deg, color-mix(in srgb, var(--accent-soft) 65%, var(--surface)) 0%, var(--surface) 62%); }
.card-mark { position: absolute; top: 10px; left: 10px; display: inline-flex; align-items: center; gap: 3px; font-size: 10.5px; font-weight: 600; color: var(--accent-text); background: var(--accent-soft); border-radius: 999px; padding: 1px 7px; }
.avatar.big { width: 66px; height: 66px; font-size: 26px; border-radius: 14px; margin: 6px 0 4px; border: 2px solid var(--surface); box-shadow: 0 2px 10px rgba(0, 0, 0, .14); image-rendering: pixelated; }
.avatar.big.microsoft { background: var(--accent-soft); color: var(--accent-text); }
.avatar.big[style*="background-image"] { border-color: var(--surface-3); }
.card-name { font-size: 15px; font-weight: 700; max-width: 100%; }
.card-kind { display: inline-flex; gap: 5px; align-items: center; }
.card-detail { line-height: 1.5; }
.card-uuid { max-width: 100%; font-family: var(--mono); font-size: 10.5px; }
.card-del { margin-top: 2px; opacity: .65; }
.account-card:hover .card-del { opacity: 1; }
.grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 12px; margin-top: 10px; }
.panel { padding: 14px 16px; }
.code-box { margin-top: 8px; padding: 14px; border-radius: 12px; background: var(--surface-2); border: 1px dashed var(--border-strong); }
.code { font-family: var(--mono); font-size: 24px; letter-spacing: 0.18em; font-weight: 600; color: var(--accent-text); margin-top: 6px; user-select: text; }
.link { color: var(--accent-text); text-decoration: underline; cursor: pointer; user-select: text; }
.mono { font-family: var(--mono); }
.card-kind .chip { height: 22px; }
</style>
