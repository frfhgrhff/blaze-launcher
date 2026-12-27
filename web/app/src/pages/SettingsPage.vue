<template>
  <div class="page settings">
    <div class="head">
      <div>
        <div class="page-title">设置</div>
        <div class="page-sub">外观 · Java 与内存 · 启动与安装 · 下载 · 更新 · 账号与密钥 · Breez Agent · 关于 <span class="tiny muted">（账号管理已独立成页）</span></div>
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

      <!-- Java 与内存（合并为一组：检测 / 下载 Java + 内存设置） -->
      <section class="card group">
        <div class="group-title"><Icon name="cpu" :size="16" /> Java 与内存</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">本机 Java</div><div class="tiny muted">自动检测到的 Java 运行时；「重新检测」会强制重新扫描本机。</div></div>
          <button class="btn sm" :disabled="javaBusy" @click="detectJava(true)"><Icon name="refresh" :size="13" :class="{ spin: javaBusy }" /> {{ javaBusy ? '扫描中…' : '重新检测' }}</button>
        </div>
        <div v-if="javas.length" class="java-list">
          <div v-for="j in javas" :key="j.path" class="java-row" :class="{ selected: s.customJavaPath === j.path }">
            <span class="chip accent num">Java {{ j.major }}</span>
            <span class="grow mono ellipsis" :title="j.path" style="font-size: 11.5px; user-select: text">{{ j.path }}</span>
            <span class="tiny muted">{{ j.vendor }} · {{ j.arch }}</span>
            <button class="btn sm ghost" :disabled="s.customJavaPath === j.path" @click="patch({ customJavaPath: j.path })">{{ s.customJavaPath === j.path ? '正在使用' : '使用' }}</button>
          </div>
        </div>
        <div v-else class="tiny muted" style="padding: 6px 0 10px">{{ javaMsg || '还没有检测到 Java：点右上角「重新检测」，或者直接在下面下载一个。' }}</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">下载 Java（Temurin，装进启动器数据目录）</div><div class="tiny muted">选主版本后直接下载；装好后会自动出现在上面的列表里，不影响系统 Java。</div></div>
          <select v-model.number="javaMajor" class="select" style="width: 90px" :disabled="javaInstalling"><option v-for="m in [8, 17, 21, 25]" :key="m" :value="m">Java {{ m }}</option></select>
          <button class="btn sm primary" :disabled="javaInstalling" @click="installJava"><Icon :name="javaInstalling ? 'refresh' : 'download'" :size="13" :class="{ spin: javaInstalling }" /> {{ javaInstalling ? '下载安装中…' : '下载并安装' }}</button>
        </div>
        <div v-if="javaProgress" class="tiny muted mono" style="margin: 2px 0 8px; white-space: pre-wrap; max-height: 66px; overflow: auto">{{ javaProgress }}</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">当前指定的 Java</div><div class="tiny muted mono" style="word-break: break-all">{{ s.customJavaPath || (s.autoJava ? '自动选择（按游戏版本从检测结果里挑选）' : '未指定') }}</div></div>
          <button v-if="s.customJavaPath" class="btn sm ghost" @click="patch({ customJavaPath: '', autoJava: true })">恢复自动选择</button>
          <button class="btn sm ghost" @click="patch({ autoJava: !s.autoJava })">{{ s.autoJava ? '关闭自动选择' : '开启自动选择' }}</button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">最大内存 (MB)</div><div class="tiny muted">给游戏 JVM 的堆上限（-Xmx）。</div></div>
          <input v-model.number="s.maxMemoryMb" type="number" min="256" step="256" class="input num" style="width: 110px" @change="patch({ maxMemoryMb: Number(s.maxMemoryMb), smartMemory: false })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">最小内存 (MB)</div><div class="tiny muted">JVM 初始堆大小（-Xms）。</div></div>
          <input v-model.number="s.minMemoryMb" type="number" min="128" step="128" class="input num" style="width: 110px" @change="patch({ minMemoryMb: Number(s.minMemoryMb) })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">智能内存</div><div class="tiny muted">按当前实例的模组数量和本机物理内存自动推荐堆大小。</div></div>
          <button class="switch" :class="{ on: s.smartMemory }" @click="patch({ smartMemory: !s.smartMemory })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">缺少 Java 时自动下载</div><div class="tiny muted">启动游戏发现没有合适的 Java 时自动下载到启动器数据目录。</div></div>
          <button class="switch" :class="{ on: s.autoCheckJava }" @click="patch({ autoCheckJava: !s.autoCheckJava })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">JVM 参数</div><div class="tiny muted">高级选项，留空使用默认。</div></div>
          <input v-model="s.jvmArgs" class="input" style="width: 420px; max-width: 50vw" @change="patch({ jvmArgs: s.jvmArgs })" />
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">游戏参数</div><div class="tiny muted">附加给 Minecraft 的命令行参数。</div></div>
          <input v-model="s.gameArgs" class="input" style="width: 420px; max-width: 50vw" @change="patch({ gameArgs: s.gameArgs })" />
        </div>
      </section>

      <!-- 启动与安装 -->
      <section class="card group">
        <div class="group-title"><Icon name="play" :size="16" /> 启动与安装</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">全屏启动</div><div class="tiny muted">游戏启动后直接进入全屏。</div></div>
          <button class="switch" :class="{ on: s.fullscreen }" @click="patch({ fullscreen: !s.fullscreen })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">显示游戏控制台</div><div class="tiny muted">查看游戏实时日志输出与报错。</div></div>
          <button class="switch" :class="{ on: s.showGameConsole }" @click="patch({ showGameConsole: !s.showGameConsole })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">启动前检查文件完整性</div><div class="tiny muted">校验 libraries / 客户端 jar / 资源索引。</div></div>
          <button class="switch" :class="{ on: s.autoVerifyFiles }" @click="patch({ autoVerifyFiles: !s.autoVerifyFiles })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">检查游戏文件版本</div><div class="tiny muted">启动时检查缺失 / 损坏的游戏文件并给出提示。</div></div>
          <button class="switch" :class="{ on: s.checkGameFile }" @click="patch({ checkGameFile: !s.checkGameFile })"></button>
        </div>
        <div class="set-row" style="align-items: flex-start">
          <div class="grow"><div class="set-name">游戏目录</div><div class="tiny muted">扫描实例的 .minecraft 目录（可以给多个）。</div>
            <div v-for="d in (s.gameDirs || [])" :key="d" class="tiny mono" style="margin-top: 4px; word-break: break-all; user-select: text">{{ d }}</div>
          </div>
          <input v-model="newGameDir" class="input mono" style="width: 320px; max-width: 42vw" placeholder="D:\\.minecraft" @keyup.enter="addGameDir" />
          <button class="btn sm" @click="addGameDir">添加目录</button>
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

      <!-- 更新 -->
      <section class="card group">
        <div class="group-title"><Icon name="cloud" :size="16" /> 更新</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">检查更新并提示</div><div class="tiny muted">启动器启动后检查新版本，有新版本时提示。</div></div>
          <button class="switch" :class="{ on: s.notifyUpdate }" @click="patch({ notifyUpdate: !s.notifyUpdate })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">自动更新启动器</div><div class="tiny muted">发现新版本时自动下载替换（重启后生效）。</div></div>
          <button class="switch" :class="{ on: s.autoUpdate }" @click="patch({ autoUpdate: !s.autoUpdate })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">自动更新资源</div><div class="tiny muted">启动实例前自动补齐 / 更新缺失的资源。</div></div>
          <button class="switch" :class="{ on: s.autoUpdateResources }" @click="patch({ autoUpdateResources: !s.autoUpdateResources })"></button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">自定义更新源</div><div class="tiny muted">留空使用默认检查地址；可填镜像地址。</div></div>
          <input v-model="s.customUpdateSource" class="input mono" style="width: 360px; max-width: 42vw" placeholder="https://…" @change="patch({ customUpdateSource: s.customUpdateSource })" />
        </div>
      </section>
      <!-- 账号 / 密钥 -->
      <section class="card group">
        <div class="group-title"><Icon name="key" :size="16" /> 账号与密钥</div>
        <div class="set-row">
          <div class="grow"><div class="set-name">微软应用客户端 ID</div><div class="tiny muted">留空即使用内置公共客户端（与 Axolotl 相同的公开桌面应用 ID，不需要自己申请）；也可以在 Azure 注册自己的「移动和桌面应用」后填在这里覆盖。</div></div>
          <input v-model="s.microsoftClientId" class="input mono" style="width: 320px; max-width: 42vw" placeholder="留空 = 内置公共客户端" @change="patch({ microsoftClientId: s.microsoftClientId })" />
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

      <!-- Breez Agent -->
      <section class="card group">
        <div class="group-title"><Icon name="sparkles" :size="16" /> Breez Agent</div>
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
          <button class="btn sm primary" @click="navigate('assistant')"><Icon name="sparkles" :size="13" /> 打开 Breez Agent</button>
        </div>
      </section>

      <!-- 维护 / 测速 / 更新（对齐旧版 SettingsPage 的功能） -->
      <section class="card group">
        <div class="group-title"><Icon name="refresh" :size="16" /> 维护 · 测速 · 更新</div>
        <div class="set-row" style="align-items: flex-start">
          <div class="grow">
            <div class="set-name">下载源测速</div>
            <div class="tiny muted">用同一份版本清单小文件测试官方 / BMCLAPI / MCIM 的首字节延迟与速度，方便决定「下载源」选自动还是指定镜像。</div>
            <div v-if="speedResults.length" class="speed-list">
              <div v-for="r in speedResults" :key="r.name" class="tiny" :class="r.ok ? 'ok-text' : 'muted'">{{ r.describe }}</div>
            </div>
          </div>
          <button class="btn sm" :disabled="speedBusy" @click="runSpeedTest"><Icon name="refresh" :size="13" :class="{ spin: speedBusy }" /> {{ speedBusy ? '测速中…' : '测试下载源' }}</button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">清理启动器缓存</div><div class="tiny muted">{{ cacheMsg || '清理启动器缓存目录里可重新生成的临时文件（不影响存档、实例与已安装内容）。' }}</div></div>
          <button class="btn sm" :disabled="cacheBusy" @click="cleanCache"><Icon name="trash" :size="13" :class="{ spin: cacheBusy }" /> {{ cacheBusy ? '清理中…' : '清理启动器缓存' }}</button>
        </div>
        <div class="set-row" style="align-items: flex-start">
          <div class="grow">
            <div class="set-name">检查更新</div>
            <div class="tiny muted">{{ updateMsg || '向 GitHub Releases 查询最新正式版本（自动尝试可用代理）。' }}</div>
            <div v-if="updateInfo?.hasUpdate && updateInfo.downloadUrl" class="tiny" style="margin-top: 4px"><a class="link" @click="openUrl(updateInfo.downloadUrl)">前往下载 {{ updateInfo.latestTag }}</a></div>
          </div>
          <button class="btn sm" :disabled="updateBusy" @click="checkUpdate"><Icon name="cloud" :size="13" :class="{ spin: updateBusy }" /> {{ updateBusy ? '检查中…' : '检查更新' }}</button>
        </div>
        <div class="set-row">
          <div class="grow"><div class="set-name">目录快捷入口</div><div class="tiny muted">数据目录 / 日志 / 缓存 / 皮肤目录</div></div>
          <button class="btn sm" @click="openDir('logs')"><Icon name="terminal" :size="13" /> 日志</button>
          <button class="btn sm" @click="openDir('cache')"><Icon name="layers" :size="13" /> 缓存</button>
          <button class="btn sm" @click="openDir('skins')"><Icon name="palette" :size="13" /> 皮肤</button>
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
import { computed, onMounted, onUnmounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke, onEvent } from '../bridge';
import { state, toast, applyTheme, applyAccent, updateSettings, navigate } from '../store';

const s = ref<any>(null);
const accents = ['#3b82f6', '#22a06b', '#8b5cf6', '#e07a3f', '#d94a6a', '#0ea5b7'];
const javas = ref<any[]>([]);
const javaBusy = ref(false);
const javaMsg = ref('');
const javaMajor = ref(21);
const javaInstalling = ref(false);
const javaProgress = ref('');
const newGameDir = ref('');
let offJavaLog: (() => void) | null = null;

async function detectJava(force = false) {
  if (javaBusy.value) return;
  javaBusy.value = true; javaMsg.value = '';
  try {
    const res = await invoke<any>('java.list', { force }, 120000);
    if (res?.ok) { javas.value = res.javas || []; javaMsg.value = javas.value.length ? '' : '本机没有检测到 Java（可以点「下载并安装」）。'; }
    else { javaMsg.value = res?.error || '检测 Java 失败'; }
  } catch (e: any) { javaMsg.value = e.message; }
  finally { javaBusy.value = false; }
}
async function installJava() {
  if (javaInstalling.value) return;
  javaInstalling.value = true; javaProgress.value = `正在下载 Java ${javaMajor.value}…`;
  try {
    const res = await invoke<any>('java.install', { major: javaMajor.value }, 600000);
    javaProgress.value = res?.message || res?.error || '';
    if (res?.ok) { toast(res.message || 'Java 已安装', 'ok', 5000); await detectJava(true); }
    else toast(res?.error || '下载 Java 失败', 'error', 6000);
  } catch (e: any) { javaProgress.value = e.message; toast(e.message, 'error', 6000); }
  finally { javaInstalling.value = false; }
}
async function addGameDir() {
  const dir = (newGameDir.value || '').trim();
  if (!dir) return;
  const cur = [...(s.value?.gameDirs || [])];
  if (!cur.some((d: string) => d.toLowerCase() === dir.toLowerCase())) cur.push(dir);
  newGameDir.value = '';
  await patch({ gameDirs: cur });
}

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
    detectJava(false);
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
function openDir(which: string) { invoke('app.openDir', { which }).catch(() => {}); }
function openUrl(url: string) { if (url) invoke('app.openUrl', { url }).catch(() => {}); }

const speedBusy = ref(false);
const speedResults = ref<any[]>([]);
async function runSpeedTest() {
  if (speedBusy.value) return;
  speedBusy.value = true; speedResults.value = [];
  try {
    const res = await invoke<any>('app.speedTest', {}, 120000);
    if (!res?.ok) { toast(res?.error || '测速失败', 'error', 5000); return; }
    speedResults.value = res.results || [];
    toast('下载源测速完成', 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
  finally { speedBusy.value = false; }
}
const cacheBusy = ref(false);
const cacheMsg = ref('');
async function cleanCache() {
  if (cacheBusy.value) return;
  cacheBusy.value = true;
  try {
    const res = await invoke<any>('app.cleanCache', { scope: 'launcher' }, 120000);
    cacheMsg.value = res?.ok ? res.message : (res?.error || '清理失败');
    toast(cacheMsg.value, res?.ok ? 'ok' : 'error', 5000);
  } catch (e: any) { cacheMsg.value = e.message; toast(e.message, 'error'); }
  finally { cacheBusy.value = false; }
}
const updateBusy = ref(false);
const updateMsg = ref('');
const updateInfo = ref<any>(null);
async function checkUpdate() {
  if (updateBusy.value) return;
  updateBusy.value = true; updateInfo.value = null;
  try {
    const res = await invoke<any>('app.checkUpdate', {}, 120000);
    if (!res?.ok) { updateMsg.value = res?.error || '检查更新失败'; toast(updateMsg.value, 'error', 5000); return; }
    updateInfo.value = res; updateMsg.value = res.message;
    toast(res.message, res.hasUpdate ? 'info' : 'ok', 5000);
  } catch (e: any) { updateMsg.value = e.message; toast(e.message, 'error'); }
  finally { updateBusy.value = false; }
}

onMounted(() => {
  offJavaLog = onEvent('java.log', (p: any) => { if (p?.message) javaProgress.value = String(p.message); });
  reload();
});
onUnmounted(() => { offJavaLog?.(); });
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
.java-list { display: flex; flex-direction: column; gap: 3px; margin: 4px 0 10px; max-height: 190px; overflow-y: auto; }
.java-row { display: flex; align-items: center; gap: 8px; padding: 6px 8px; border-radius: 9px; border: 1px solid var(--border); background: var(--surface-2); }
.java-row.selected { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.speed-list { display: flex; flex-direction: column; gap: 3px; margin-top: 6px; line-height: 1.55; }
.ok-text { color: var(--ok); }
</style>
