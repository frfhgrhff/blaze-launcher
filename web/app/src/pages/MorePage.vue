<template>
  <div class="page more">
    <div class="head">
      <div>
        <div class="page-title">更多</div>
        <div class="page-sub">常用工具入口</div>
      </div>
    </div>

    <div class="grid">
      <div v-for="m in tools" :key="m.key" class="card tool" @click="navigate(m.key)">
        <div class="tool-icon"><Icon :name="m.icon" :size="20" /></div>
        <div class="grow">
          <div class="tool-title">{{ m.title }}</div>
          <div class="tiny muted">{{ m.desc }}</div>
        </div>
        <Icon name="chevron-right" :size="16" class="muted" />
      </div>
    </div>

    <div class="card legacy">
      <div class="section-title"><Icon name="info" :size="15" /> 旧版完整界面（回退入口）</div>
      <div class="tiny muted" style="margin-top: 6px; line-height: 1.75">
        上面的工具都已经有新版本页面。更细的旧版功能（例如助手的本地指令、服务器属性详细设置、基岩版存档互转）仍保留在旧的 Avalonia 界面里——点一下会用旧界面打开首页。
      </div>
      <div class="legacy-list">
        <button v-for="m in legacy" :key="m.page" class="legacy-item" @click="openLegacy(m)">
          <span class="tool-icon" style="width: 32px; height: 32px; border-radius: 9px"><Icon :name="m.icon" :size="16" /></span>
          <span class="grow" style="text-align: left">
            <span class="legacy-name">{{ m.title }}</span>
            <span class="tiny muted legacy-desc">{{ m.desc }}</span>
          </span>
          <Icon name="external" :size="14" class="muted" />
        </button>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { navigate, toast, type PageKey } from '../store';

const tools: { key: PageKey; title: string; desc: string; icon: string }[] = [
  { key: 'download', title: '资源下载', desc: 'Modrinth / CurseForge 搜索并安装模组、整合包、资源包、光影', icon: 'download' },
  { key: 'tasks', title: '下载任务', desc: '查看正在下载的文件类型、速度与进度', icon: 'tasks' },
  { key: 'seedmap', title: '种子地图', desc: '按种子预览群系与结构；每个结构有图标，可按三个维度筛选', icon: 'map' },
  { key: 'chunk', title: '区块编辑', desc: '查看 / 重新生成 / 替换为空气 / 复制 / 剪切 / 粘贴真实区块', icon: 'layers' },
  { key: 'projection', title: '投影蓝图库', desc: '从 MCS 蓝图站拉取，按实例版本筛选，不显示高于实例版本的投影', icon: 'cube' },
  { key: 'install', title: '安装版本', desc: '下载新版本或导入已有版本', icon: 'plus' },
  { key: 'instances', title: '实例库', desc: '管理实例、世界、模组与服务器', icon: 'library' },
  { key: 'settings', title: '设置', desc: '主题、强调色、下载、账号与密钥', icon: 'settings' },
  { key: 'skin', title: '皮肤', desc: '内置 / 本地皮肤列表，导入 PNG，切换离线皮肤', icon: 'palette' },
  { key: 'netease', title: '网易服务器', desc: '记录常用服务器地址；Java 实例直连启动，基岩版唤起', icon: 'server' },
  { key: 'link', title: '联机', desc: 'Terracotta 局域网联机：启动组件、创建房间、输入房间码加入', icon: 'link' },
  { key: 'bedrock', title: '基岩版', desc: '检测本机 Minecraft for Windows、存档目录与启动', icon: 'box' },
  { key: 'server', title: '服务器', desc: '新建本地服务端（原版 / Paper / Fabric / Forge…），启动 / 停止、控制台指令', icon: 'server' },
  { key: 'bot', title: '假人 BOT', desc: '通过 RCON + Carpet 的 /player 指令生成与控制假人', icon: 'users' },
  { key: 'editor', title: '文件编辑器', desc: '编辑实例目录里的配置文件与文本文件（options.txt、config 等），直接保存', icon: 'terminal' },
  { key: 'assistant', title: 'Breez Agent', desc: '启动器内置对话助手（需要可用的模型提供方 / API Key，在「设置 → Breez Agent」里配置）', icon: 'sparkles' },
];

// 回退入口：通过 app.openLegacy 用旧的 Avalonia 界面打开首页（旧页面全部原样保留）
const legacy: { page: string; title: string; desc: string; icon: string }[] = [
  { page: 'home', title: '旧版完整界面', desc: '打开旧版 Avalonia 界面（首页），所有旧功能都在那里', icon: 'home' },
];

async function openLegacy(m: { page: string; title: string }) {
  try {
    const res = await invoke<any>('app.openLegacy', { page: m.page });
    if (res?.ok) toast('已用旧版界面打开「' + m.title + '」', 'ok');
    else toast(res?.error || '打开失败', 'error');
  } catch (e: any) { toast(e.message, 'error'); }
}
</script>

<style scoped>
.head { margin-bottom: 16px; }
.grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(320px, 1fr)); gap: 12px; }
.tool { display: flex; align-items: center; gap: 12px; padding: 14px 16px; cursor: pointer; transition: box-shadow var(--dur) var(--ease), transform var(--dur-fast) var(--ease); }
.tool:hover { box-shadow: var(--shadow-2); }
.tool:active { transform: scale(0.995); }
.tool-icon { width: 38px; height: 38px; border-radius: 11px; background: var(--accent-soft); color: var(--accent-text); display: flex; align-items: center; justify-content: center; flex: none; }
.tool-title { font-size: 13.5px; font-weight: 600; }
.legacy { margin-top: 16px; padding: 14px 18px; }
.mono { font-family: var(--mono); font-size: 11.5px; background: var(--surface-3); padding: 1px 5px; border-radius: 5px; }
.legacy-list { display: grid; grid-template-columns: repeat(auto-fill, minmax(300px, 1fr)); gap: 8px; margin-top: 10px; }
.legacy-item { display: flex; align-items: center; gap: 10px; padding: 8px 10px; border: 1px solid var(--border); border-radius: 10px; background: var(--surface-2); color: var(--text); cursor: pointer; font: inherit; transition: background var(--dur-fast) var(--ease), border-color var(--dur-fast) var(--ease), transform var(--dur-fast) var(--ease); }
.legacy-item:hover { background: var(--surface-3); border-color: var(--border-strong); }
.legacy-item:active { transform: scale(0.99); }
.legacy-name { display: block; font-size: 12.5px; font-weight: 600; }
.legacy-desc { display: block; line-height: 1.45; }
</style>
