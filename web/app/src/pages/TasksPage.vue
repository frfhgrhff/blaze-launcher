<template>
  <div class="page tasks">
    <div class="head">
      <div>
        <div class="page-title">下载任务</div>
        <div class="page-sub">实时显示正在下载的文件类型、进度与速度</div>
      </div>
      <div class="row">
        <button class="btn sm" :disabled="!hasFinished" @click="clearFinished"><Icon name="check" :size="14" /> 清理已完成</button>
        <button class="btn sm danger" :disabled="!active.length" @click="cancelAll"><Icon name="x" :size="14" /> 全部取消</button>
      </div>
    </div>

    <!-- 总览 -->
    <div class="card overview">
      <div class="ov-main">
        <div class="ov-num num">{{ fmtSpeed(tasks.overallSpeed) }}</div>
        <div class="tiny muted">总下载速度</div>
      </div>
      <div class="ov-sep"></div>
      <div class="ov-main">
        <div class="ov-num num">{{ active.length }}</div>
        <div class="tiny muted">进行中的任务</div>
      </div>
      <div class="ov-sep"></div>
      <div class="ov-main">
        <div class="ov-num num">{{ tasks.overall.toFixed(0) }}%</div>
        <div class="tiny muted">总体进度</div>
      </div>
      <div class="grow"></div>
      <div class="ov-active" v-if="active.length">
        <div class="tiny muted">正在下载</div>
        <div class="ov-files">
          <span v-for="f in activeFiles" :key="f" class="chip accent">{{ f }}</span>
        </div>
      </div>
    </div>

    <div v-if="all.length" class="task-list">
      <div v-for="t in all" :key="t.id" class="card task" :class="t.state">
        <div class="task-top">
          <div class="task-state-dot" :class="t.state"></div>
          <div class="grow">
            <div class="row" style="gap: 8px">
              <div class="task-name ellipsis">{{ t.name }}</div>
              <span class="chip" :class="stateClass(t.state)">{{ t.stateText }}</span>
            </div>
            <div class="tiny muted task-current" v-if="t.state === 'running'">
              {{ t.currentText || (t.activeItems?.length ? '准备下载下一个文件…' : '正在准备…') }}
            </div>
            <div class="tiny danger" v-else-if="t.error">{{ t.error }}</div>
          </div>
          <div class="task-speed num" v-if="t.state === 'running'">{{ fmtSpeed(t.speed) }}</div>
          <div class="row" style="gap: 4px">
            <button v-if="t.state === 'running'" class="icon-btn" title="暂停" @click="pause(t)"><Icon name="pause" :size="15" /></button>
            <button v-else-if="t.state === 'paused'" class="icon-btn" title="继续" @click="resume(t)"><Icon name="play" :size="15" /></button>
            <button v-if="!isFinished(t.state)" class="icon-btn" title="取消" @click="cancel(t)"><Icon name="x" :size="16" /></button>
          </div>
        </div>

        <div class="progress-track" :class="{ active: t.state === 'running' }">
          <div class="progress-fill" :style="{ width: t.percent + '%' }"></div>
        </div>

        <div class="task-meta tiny muted">
          <span class="num">{{ t.percent.toFixed(1) }}%</span>
          <span v-if="t.total > 0" class="num">{{ fmtBytes(t.received) }} / {{ fmtBytes(t.total) }}</span>
          <span v-if="t.totalItems" class="num">文件 {{ t.completed }} / {{ t.totalItems }}</span>
          <span v-if="t.connections" class="num">{{ t.connections }} 条连接</span>
          <span v-if="t.etaSeconds > 0 && t.state === 'running'">剩余 {{ fmtEta(t.etaSeconds) }}</span>
          <span class="grow"></span>
          <span v-if="t.state === 'completed' && t.finishedAt">{{ fmtTime(t.finishedAt) }} 完成</span>
        </div>

        <!-- 正在下载的文件列表（版本安装时能看清 JAR / JSON / 资源 / Fabric 等） -->
        <div v-if="t.state === 'running' && t.activeItems?.length" class="active-items">
          <div v-for="(f, i) in t.activeItems" :key="i" class="active-item">
            <Icon :name="fileIcon(f)" :size="13" />
            <span class="ellipsis">{{ f }}</span>
          </div>
          <span v-if="t.totalItems > t.completed + t.activeItems.length" class="tiny muted">
            还有 {{ t.totalItems - t.completed - t.activeItems.length }} 个文件排队中
          </span>
        </div>
      </div>
    </div>

    <div v-else class="empty card">
      <div class="empty-icon"><Icon name="tasks" :size="20" /></div>
      <div class="empty-title">还没有下载任务</div>
      <div class="tiny">安装版本或下载资源时，进度会实时显示在这里。</div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast, fmtBytes, fmtSpeed, fmtEta, fmtTime } from '../store';

const tasks = computed(() => state.tasks || { tasks: [], overall: 0, overallSpeed: 0 });
const all = computed(() => tasks.value.tasks || []);
const active = computed(() => all.value.filter((t: any) => t.state === 'running' || t.state === 'waiting' || t.state === 'paused'));
const hasFinished = computed(() => all.value.some((t: any) => isFinished(t.state)));
const activeFiles = computed(() => {
  const out: string[] = [];
  for (const t of active.value) {
    if (t.currentText) out.push(t.currentText.replace('正在下载 ', ''));
    if (out.length >= 4) break;
  }
  return out;
});

function isFinished(s: string) { return s === 'completed' || s === 'failed' || s === 'cancelled'; }
function stateClass(s: string) {
  return s === 'running' ? 'accent' : s === 'completed' ? 'ok' : s === 'failed' ? 'danger' : s === 'paused' ? 'warn' : '';
}
function fileIcon(f: string) {
  const l = f.toLowerCase();
  if (l.includes('.json') || l.startsWith('资源索引')) return 'terminal';
  if (l.includes('libraries/') || l.endsWith('.jar')) return 'package';
  if (l.includes('.zip')) return 'box';
  return 'download';
}

async function cancel(t: any) { try { await invoke('tasks.cancel', { id: t.id }); } catch { /* ignore */ } }
async function pause(t: any) { try { await invoke('tasks.pause', { id: t.id }); } catch { /* ignore */ } }
async function resume(t: any) { try { await invoke('tasks.resume', { id: t.id }); } catch { /* ignore */ } }
async function clearFinished() { try { state.tasks = await invoke('tasks.clearFinished'); } catch (e: any) { toast(e.message, 'error'); } }
async function cancelAll() { try { await invoke('tasks.cancelAll'); toast('已取消全部任务', 'info'); } catch { /* ignore */ } }
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; }
.overview { display: flex; align-items: center; gap: 18px; padding: 16px 20px; margin-bottom: 14px; flex-wrap: wrap; }
.ov-main { display: flex; flex-direction: column; gap: 2px; min-width: 84px; }
.ov-num { font-size: 20px; font-weight: 600; }
.ov-sep { width: 1px; height: 30px; background: var(--border); }
.ov-active { display: flex; flex-direction: column; gap: 4px; max-width: 420px; }
.ov-files { display: flex; gap: 4px; flex-wrap: wrap; }
.task-list { display: flex; flex-direction: column; gap: 10px; }
.task { padding: 14px 16px; display: flex; flex-direction: column; gap: 9px; }
.task.failed { border-color: color-mix(in srgb, var(--danger) 35%, var(--border)); }
.task-top { display: flex; align-items: flex-start; gap: 10px; }
.task-state-dot { width: 8px; height: 8px; border-radius: 50%; margin-top: 6px; flex: none; background: var(--text-3); }
.task-state-dot.running { background: var(--accent); box-shadow: 0 0 0 3px var(--accent-soft); }
.task-state-dot.completed { background: var(--ok); }
.task-state-dot.failed { background: var(--danger); }
.task-state-dot.paused { background: var(--warn); }
.task-name { font-size: 13.5px; font-weight: 600; }
.task-current { margin-top: 2px; }
.task-speed { font-size: 14px; font-weight: 600; color: var(--accent-text); white-space: nowrap; }
.progress-track { height: 6px; border-radius: 4px; background: var(--surface-3); overflow: hidden; }
.progress-fill { height: 100%; border-radius: 4px; background: var(--accent); transition: width 400ms var(--ease); }
.task.completed .progress-fill { background: var(--ok); }
.task.failed .progress-fill { background: var(--danger); }
.progress-track.active .progress-fill {
  background-image: linear-gradient(90deg, transparent 0%, rgba(255,255,255,0.28) 50%, transparent 100%);
  background-size: 200% 100%;
  animation: shimmer 1.4s linear infinite;
}
@keyframes shimmer { from { background-position: 200% 0; } to { background-position: -200% 0; } }
.task-meta { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
.active-items { display: flex; flex-wrap: wrap; gap: 6px; padding-top: 4px; }
.active-item { display: inline-flex; align-items: center; gap: 5px; max-width: 280px; height: 24px; padding: 0 8px; border-radius: 7px; background: var(--surface-2); border: 1px solid var(--border); font-size: 11.5px; color: var(--text-2); }
.danger { color: var(--danger); }
</style>
