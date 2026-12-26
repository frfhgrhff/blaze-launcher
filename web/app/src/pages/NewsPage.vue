<template>
  <div class="page news">
    <div class="head">
      <div>
        <div class="page-title">新闻</div>
        <div class="page-sub">Breeze Launcher 的更新动态、使用提示与社区资讯</div>
      </div>
      <button class="btn" @click="open('https://github.com/frfhgrhff/blaze-launcher/releases')"><Icon name="external" :size="14" /> GitHub Releases</button>
    </div>

    <div class="featured card">
      <div class="feat-mark">最新版本</div>
      <div class="feat-title">Breeze Launcher 5.1.0：噪声地形高度、编辑器对标 MCA Selector、Breez Agent</div>
      <div class="feat-desc">种子地图 3D 改用 cubiomes 地表密度噪声高度；区块编辑加入条件筛选、字段修改、旋转 / 镜像粘贴与叠加层；Breez Agent 在新版界面直接执行本地动作；服务器属性、基岩存档互转、项目编译全部回到新版。</div>
      <div class="row wrap" style="gap: 8px; margin-top: 12px">
        <button class="btn sm primary" @click="open('https://github.com/frfhgrhff/blaze-launcher/releases/tag/v5.1.0')"><Icon name="download" :size="13" /> 查看 5.1.0 发布说明</button>
        <span class="chip">2026-12-20</span>
        <span class="chip accent">更新</span>
      </div>
    </div>

    <div class="news-grid">
      <article v-for="n in items" :key="n.title" class="card news-card">
        <div class="row" style="gap: 6px; flex-wrap: wrap">
          <span class="chip" :class="n.kind === '更新' ? 'accent' : n.kind === '提示' ? 'ok' : ''">{{ n.kind }}</span>
          <span class="tiny muted">{{ n.date }}</span>
        </div>
        <div class="news-title">{{ n.title }}</div>
        <div class="news-body">{{ n.body }}</div>
        <button v-if="n.url" class="btn sm ghost" style="align-self: flex-start; margin-top: 4px" @click="open(n.url)"><Icon name="external" :size="13" /> {{ n.linkText || '了解更多' }}</button>
      </article>
    </div>

    <div class="card note">
      <div class="section-title"><Icon name="info" :size="15" /> 参考与致谢</div>
      <div class="tiny muted" style="line-height: 1.85; margin-top: 6px">
        设计参考了社区开源启动器（Axolotl Launcher、PCL-Living-Fork、HMCL 等）的公开行为与思路，代码由本项目独立实现；参考源码副本放在研发目录 <span class="mono">_research/launchers</span>，不随安装包分发。
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';

const items: { kind: string; date: string; title: string; body: string; url: string; linkText?: string }[] = [
  { kind: '提示', date: '2026-12-26', title: '新的侧边栏与首页', body: '侧边栏折叠为纯图标，悬停图标即可看到模块名字；首页改为问候语 + 最近游玩 / 固定世界 / 固定服务器 / 游戏日历四张卡片。', url: '' },
  { kind: '提示', date: '2026-12-20', title: '3D 漫游怎么用', body: '种子地图里切到 3D 漫游后：点击画面锁定鼠标，WASD 移动、空格 / E 上升、Shift / Q 下降、滚轮调速、R 回到初始视角。地图上先选好坐标按 V 可以直接飞过去。', url: '' },
  { kind: '更新', date: '2026-12-20', title: '区块编辑：MCA Selector 风格工具', body: '筛选区块（含方块 / 结构 / 群系 / 时间 / 数量 / 坐标）、修改字段（替换方块、删除实体与结构、设置时间与状态等）、剪贴板旋转镜像粘贴、地图叠加层与选区 CSV 导入导出。', url: 'https://github.com/frfhgrhff/blaze-launcher/releases/tag/v5.1.0' },
  { kind: '更新', date: '2026-12-20', title: 'Breez Agent：没有模型也能回答问题', body: '默认本地模式不调用大模型：可以直接执行装版本、装模组、检查 Java、调内存、清理缓存等动作，也会回答常见用法问题。需要闲聊时再到「设置 → Breez Agent」接入大模型。', url: '' },
];
function open(url: string) { if (url) invoke('app.openUrl', { url }).catch(() => {}); }
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 16px; }
.featured { padding: 20px 22px; margin-bottom: 14px; background: linear-gradient(135deg, color-mix(in srgb, var(--accent-soft) 82%, var(--surface)) 0%, var(--surface) 70%); border-color: color-mix(in srgb, var(--accent) 30%, var(--border)); }
.feat-mark { display: inline-flex; padding: 2px 9px; border-radius: 999px; font-size: 11px; font-weight: 600; background: var(--accent); color: var(--text-invert); margin-bottom: 8px; }
.feat-title { font-size: 19px; font-weight: 700; letter-spacing: 0; }
.feat-desc { font-size: 13px; color: var(--text-2); line-height: 1.8; margin-top: 6px; max-width: 900px; }
.news-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(320px, 1fr)); gap: 12px; }
.news-card { padding: 16px 18px; display: flex; flex-direction: column; gap: 8px; }
.news-title { font-size: 14.5px; font-weight: 600; }
.news-body { font-size: 12.5px; color: var(--text-2); line-height: 1.75; }
.note { padding: 14px 18px; margin-top: 14px; margin-bottom: 20px; }
.mono { font-family: var(--mono); }
</style>
