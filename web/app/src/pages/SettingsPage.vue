<template>
  <div class="page settings">
    <div class="head">
      <div>
        <div class="page-title">设置</div>
        <div class="page-sub">外观、启动、下载与账号</div>
      </div>
      <button class="btn" @click="reload"><Icon name="refresh" :size="14" /> 重新读取</button>
    </div>

    <div v-if="!s" class="skeleton" style="height: 300px; border-radius: 14px"></div>
    <template v-else>
      <!-- 外观 -->
      <section class="card group">
        <div class="group-title"><Icon name="palette" :size="16" /> 外观</div>

        <div class="set-row">
          <div class="grow"><div class="set-name">主题</div><div class="tiny muted">默认浅色。两套主题都保证文字与背景的对比度。</div></div>
          <div class="theme-picker">
            <button class="theme-btn" :class="{ on: s.theme === 'light' }" @click="setTheme('light')"><Icon name="sun" :size="15" /> 浅色</button>
            <button class="theme-btn" :class="{ on: s.theme === 'dark' }" @click="setTheme('dark')"><Icon name="moon" :size="15" /> 深色</button>
            <button class="theme-btn" :class="{ on: s.theme === 'system' }" @click="setTheme('system')"><Icon name="cpu" :size="15" /> 跟随系统</button>
          </div>
        </div>

        <div class="set-row">
          <div class="grow"><div class="set-name">强调色</div><div class="tiny muted">用于按钮、选中状态与进度。</div></div>
          <div class="row" style="gap: 6px">
            <button v-for="c in accents" :key="c" class="swatch" :class="{ on: (s.accentColor || '').toLowerCase() === c.toLowerCase() }"
                    :style="{ background: c }" :title="c" @click="setAccent(c)"></button>
            <input type="color" class="color-input" :value="s.accentColor || '#3b82f6'" @change="setAccent(($event.target as HTMLInputElement).value)" title="自定义颜色" />
          </div>
        </div>

        <div class="set-row">
          <div class="grow"><div class="set-name">界面动效</div><div class="tiny muted">页面切换、弹窗与按钮的过渡动画。关闭后立即生效。</div></div>
          <button class="switch" :class="{ on: s.animations }" @click="patch({ animations: !s.animations })"></button>
        </div>
      </section>

      <!-- 启动 -->
      <section class="card group">
        <div class="group-title"><Icon name="play" :size="16" /> 启动</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">最大内存 (MB)</div><div class="tiny muted">给游戏 JVM 的堆上限。</div></div>
          <input v-model.number="s.maxMemoryMb" type="number" min="256" step="256" class="input num" style="width: 110px" @change="patch({ maxMemoryMb: Number(s.maxMemoryMb) })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">JVM 参数</div><div class="tiny muted">高级选项，留空使用默认。</div></div>
          <input v-model="s.jvmArgs" class="input" style="width: 420px; max-width: 50vw" @change="patch({ jvmArgs: s.jvmArgs })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">全屏启动</div></div>
          <button class="switch" :class="{ on: s.fullscreen }" @click="patch({ fullscreen: !s.fullscreen })"></button>
        </div>
      </section>

      <!-- 下载 -->
      <section class="card group">
        <div class="group-title"><Icon name="download" :size="16" /> 下载</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">下载源</div><div class="tiny muted">auto 会自动选择官方源或国内镜像中最快的。</div></div>
          <select v-model="s.downloadSource" class="select" style="width: 150px" @change="patch({ downloadSource: s.downloadSource })">
            <option value="auto">自动</option>
            <option value="official">官方源</option>
            <option value="mirror">镜像</option>
            <option value="thirdparty">第三方镜像</option>
          </select>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">并发连接数</div><div class="tiny muted">每个任务同时下载的文件数 / 分片数。</div></div>
          <input v-model.number="s.downloadThreads" type="number" min="1" max="256" class="input num" style="width: 90px" @change="patch({ downloadThreads: Number(s.downloadThreads) })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">限速 (MB/s)</div><div class="tiny muted">0 表示不限速。</div></div>
          <input v-model.number="s.speedLimitMb" type="number" min="0" step="0.5" class="input num" style="width: 90px" @change="patch({ speedLimitMb: Number(s.speedLimitMb), enableSpeedLimit: Number(s.speedLimitMb) > 0 })" />
        </div>
      </section>

      <!-- 账号 / 密钥 -->
      <section class="card group">
        <div class="group-title"><Icon name="key" :size="16" /> 账号与密钥</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">微软应用客户端 ID</div><div class="tiny muted">Azure 注册的「移动和桌面应用」客户端 ID。填了才能在账号面板里正版登录。</div></div>
          <input v-model="s.microsoftClientId" class="input mono" style="width: 320px; max-width: 42vw" placeholder="00000000-0000-0000-0000-000000000000" @change="patch({ microsoftClientId: s.microsoftClientId })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">CurseForge API Key</div><div class="tiny muted">可选。没有 Key 时走社区镜像，搜索同样有快速通道。</div></div>
          <input v-model="s.curseForgeApiKey" class="input mono" style="width: 320px; max-width: 42vw" placeholder="可选" @change="patch({ curseForgeApiKey: s.curseForgeApiKey })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">界面语言</div><div class="tiny muted">目前以简体中文为主。</div></div>
          <select v-model="s.language" class="select" style="width: 140px" @change="patch({ language: s.language })">
            <option value="zh-CN">简体中文</option>
            <option value="en-US">English</option>
          </select>
        </div>
      </section>

      <!-- Breeze 助手 -->
      <section class="card group">
        <div class="group-title"><Icon name="sparkles" :size="16" /> Breeze 助手</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">模型提供方</div><div class="tiny muted">{{ aiHint }}</div></div>
          <select :value="s.assistantProvider" class="select" style="width: 190px" @change="setProvider(($event.target as HTMLSelectElement).value)">
            <option v-for="p in ai?.providers || []" :key="p.key" :value="p.key">{{ p.name }}{{ p.needsKey ? '（需 Key）' : '' }}</option>
          </select>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">API Key</div><div class="tiny muted">只保存在本机设置里；不需要 Key 的提供方可以留空。</div></div>
          <input v-model="s.assistantApiKey" type="password" class="input mono" style="width: 320px; max-width: 42vw" placeholder="sk-..." @change="saveAssistant" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">模型</div><div class="tiny muted">留空使用提供方的默认模型。</div></div>
          <input v-model="s.assistantModel" class="input mono" style="width: 320px; max-width: 42vw" :placeholder="ai?.model || '默认'" @change="saveAssistant" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">接口地址（可选）</div><div class="tiny muted">自建 / 中转的 OpenAI 兼容接口地址，留空用默认。</div></div>
          <input v-model="s.assistantBaseUrl" class="input mono" style="width: 320px; max-width: 42vw" placeholder="https://…/v1" @change="saveAssistant" />
        </div>
        <div class="set-row">
          <div class="grow">
            <div class="set-name">状态</div>
            <div class="tiny muted">{{ ai?.configured ? ('已就绪：' + ai.providerName + (ai.model ? ' · ' + ai.model : '')) : (ai?.localMode ? '本地指令模式：不调用大模型（所有本地动作都可用）' : '未配置好（缺少 API Key 或提供方不可用）') }}</div>
            <div v-if="aiTest" class="tiny" :style="{ marginTop: '4px', color: aiTest.ok ? 'var(--ok)' : 'var(--warn)', whiteSpace: 'pre-wrap' }">{{ aiTest.message }}</div>
          </div>
          <button class="btn sm" :disabled="testing || !ai?.configured" @click="testAi"><Icon name="refresh" :size="13" :class="{ spin: testing }" /> {{ testing ? '测试中…' : '测试连接' }}</button>
          <button class="btn sm primary" @click="navigate('assistant')"><Icon name="sparkles" :size="13" /> 打开 Breeze 助手</button>
        </div>
      </section>

      <!-- 关于 -->
      <section class="card group">
        <div class="group-title"><Icon name="info" :size="16" /> 关于</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">Breeze Launcher {{ state.info?.version }}</div><div class="tiny muted">界面：Avalonia 壳 + WebView2（Vue 3 前端）</div></div>
          <button class="btn sm" @click="openData"><Icon name="folder" :size="13" /> 打开数据目录</button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">数据目录</div><div class="tiny muted mono" style="word-break: break-all; user-select: text">{{ state.info?.dataDir }}</div></div>
        </div>
      </section>
    </template>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast, applyTheme, applyAccent, updateSettings, navigate } from '../store';

const s = ref<any>(null);
const accents = ['#3b82f6', '#22a06b', '#8b5cf6', '#e07a3f', '#d94a6a', '#0ea5b7'];

const ai = ref<any>(null);
const aiTest = ref<any>(null);
const testing = ref(false);
const aiHint = computed(() => ai.value?.hint || '选择对话使用的模型提供方');
async function loadAi() { try { ai.value = await invoke<any>('assistant.info'); } catch { /* ignore */ } }
async function testAi() {
  if (testing.value) return;
  testing.value = true; aiTest.value = { ok: true, message: '正在发送一条测试消息…' };
  try {
    const res = await invoke<any>('assistant.test', {}, 120000);
    aiTest.value = { ok: !!res?.ok, message: res?.message || '' };
    toast(res?.ok ? '连接正常' : '连接失败', res?.ok ? 'ok' : 'error', 3000);
  } catch (e: any) { aiTest.value = { ok: false, message: e.message }; toast(e.message, 'error'); }
  finally { testing.value = false; }
}

async function reload() {
  try {
    s.value = await invoke('settings.get');
    if (s.value?.theme) applyTheme(s.value.theme);
    await loadAi();
  } catch (e: any) { toast(e.message, 'error'); }
}

async function saveAssistant() {
  if (!s.value) return;
  await patch({ assistantProvider: s.value.assistantProvider, assistantApiKey: s.value.assistantApiKey || '', assistantModel: s.value.assistantModel || '', assistantBaseUrl: s.value.assistantBaseUrl || '' });
  await loadAi();
}
async function setProvider(k: string) { s.value.assistantProvider = k; await saveAssistant(); }

async function patch(p: Record<string, any>) {
  try {
    const res = await updateSettings(p);
    s.value = { ...s.value, ...(res.settings || {}) };
    // 主题 / 强调色 / 动效开关都在 updateSettings 里统一应用到 <html>（applyTheme / applyAccent / applyAnimations）
    toast('已保存', 'ok', 1400);
  } catch (e: any) { toast(e.message, 'error'); }
}

function setTheme(t: 'light' | 'dark' | 'system') {
  patch({ theme: t });
  s.value.theme = t;
}
function setAccent(c: string) {
  s.value.accentColor = c;
  applyAccent(c);   // 立即生效，不等后端回包；随后 updateSettings 会用保存后的值再校准一次
  patch({ accentColor: c });
}
function openData() { invoke('app.openFolder', { path: state.info?.dataDir }).catch(() => {}); }

onMounted(reload);
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 16px; }
.group { padding: 16px 20px; margin-bottom: 14px; }
.group-title { display: flex; align-items: center; gap: 8px; font-size: 13.5px; font-weight: 600; margin-bottom: 8px; }
.set-row { display: flex; align-items: center; gap: 16px; padding: 10px 0; border-top: 1px solid var(--border); }
.set-row:first-of-type { border-top: none; }
.set-name { font-size: 13px; font-weight: 500; }
.theme-picker { display: inline-flex; background: var(--surface-3); border-radius: 10px; padding: 2px; }
.theme-btn { display: inline-flex; align-items: center; gap: 5px; height: 30px; padding: 0 12px; border: none; border-radius: 8px; background: transparent; color: var(--text-2); font-size: 12.5px; cursor: pointer; font-weight: 500; transition: background var(--dur) var(--ease), color var(--dur) var(--ease); }
.theme-btn.on { background: var(--surface); color: var(--text); box-shadow: var(--shadow-1); font-weight: 600; }
.swatch { width: 24px; height: 24px; border-radius: 50%; border: 2px solid var(--surface); box-shadow: 0 0 0 1px var(--border); cursor: pointer; padding: 0; transition: transform var(--dur-fast) var(--ease); }
.swatch:hover { transform: scale(1.1); }
.swatch.on { box-shadow: 0 0 0 2px var(--accent); }
.color-input { width: 28px; height: 28px; padding: 0; border: none; background: transparent; cursor: pointer; }
.mono { font-family: var(--mono); font-size: 12px; }
</style>
