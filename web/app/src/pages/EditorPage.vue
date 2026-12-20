<template>
  <div class="page editor">
    <div class="head">
      <div>
        <div class="page-title">文件编辑器</div>
        <div class="page-sub">编辑当前实例目录里的配置文件与文本文件（options.txt、config/*.json / *.toml / *.properties 等）；保存直接写入磁盘</div>
      </div>
      <div class="row" style="gap: 8px; flex-wrap: wrap">
        <select v-model="instanceName" class="select" style="width: 200px" @change="onInstanceChange">
          <option value="">选择实例</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
        </select>
        <button class="btn" :disabled="loading" @click="reloadList"><Icon name="refresh" :size="14" /> 刷新文件</button>
      </div>
    </div>

    <div class="editor-grid">
      <div class="card files">
        <input v-model="filter" class="input" style="height: 30px; font-size: 12px; margin-bottom: 8px" placeholder="过滤文件名…" />
        <div class="file-list">
          <button v-for="f in filteredFiles" :key="f.path" class="file-row" :class="{ on: f.path === currentPath }" :title="f.path" @click="openFile(f.path)">
            <Icon name="terminal" :size="13" />
            <span class="grow ellipsis">{{ f.path }}</span>
            <span class="tiny muted num">{{ fmtSize(f.size) }}</span>
          </button>
          <div v-if="!files.length" class="tiny muted" style="padding: 6px 2px">{{ listError || (instanceName ? '这个实例目录下没有可编辑的文本文件' : '先选一个实例') }}</div>
        </div>
      </div>

      <div class="card edit">
        <div class="edit-head">
          <div class="row grow" style="gap: 8px; min-width: 0">
            <span class="file-name ellipsis" :title="currentPath">{{ currentPath || '没有打开文件' }}</span>
            <span v-if="dirty" class="chip warn">未保存</span>
          </div>
          <div class="row" style="gap: 6px">
            <button class="btn sm" :disabled="!currentPath || loadingFile" @click="openFile(currentPath)"><Icon name="refresh" :size="13" /> 重新读取</button>
            <button class="btn sm primary" :disabled="!currentPath || !dirty || saving" @click="save"><Icon name="check" :size="13" /> {{ saving ? '保存中…' : '保存' }} <span class="tiny" style="opacity: .7">Ctrl+S</span></button>
          </div>
        </div>
        <textarea ref="area" v-model="text" class="code-area" spellcheck="false" wrap="off" :disabled="!currentPath"
                  :placeholder="instanceName ? '从左边选一个文件开始编辑' : '先选一个实例'" @input="dirty = true" @keydown="onKey"></textarea>
        <div class="edit-foot tiny muted">
          <span v-if="currentPath">行 {{ line }}，列 {{ col }} · {{ text.length }} 字符</span>
          <span v-else>只列出了常见的文本 / 配置扩展名；二进制文件与超过 1 MB 的文件不会出现在列表里</span>
          <span class="grow"></span>
          <span>带语法高亮 / 编译运行的完整编辑器（旧 FileEditor）仍在「更多 → 旧版完整界面」里</span>
        </div>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const files = ref<any[]>([]);
const filter = ref('');
const currentPath = ref('');
const text = ref('');
const dirty = ref(false);
const loading = ref(false);
const loadingFile = ref(false);
const saving = ref(false);
const listError = ref('');
const area = ref<HTMLTextAreaElement | null>(null);
const line = ref(1), col = ref(1);

const filteredFiles = computed(() => {
  const q = filter.value.trim().toLowerCase();
  return q ? files.value.filter((f: any) => f.path.toLowerCase().includes(q)) : files.value;
});
function fmtSize(n: number) { return n >= 1024 ? (n / 1024).toFixed(1) + ' KB' : n + ' B'; }

async function reloadList() {
  if (!instanceName.value) { files.value = []; listError.value = ''; loading.value = false; return; }
  loading.value = true; listError.value = '';
  try {
    const res = await invoke<any>('editor.list', { instance: instanceName.value });
    files.value = res?.ok ? (res.files || []) : [];
    if (!res?.ok) listError.value = res?.error || '读取失败';
  } catch (e: any) { listError.value = e.message; files.value = []; }
  finally { loading.value = false; }
}

let lastInstance = instanceName.value;
async function onInstanceChange() {
  if (instanceName.value === lastInstance) return;
  if (dirty.value && !window.confirm('当前文件有未保存的修改，切换实例会放弃这些修改，继续吗？')) {
    instanceName.value = lastInstance;   // 还原下拉框，避免把旧实例的文件保存到新实例目录
    return;
  }
  lastInstance = instanceName.value;
  // 切换实例后旧文件不再适用：清空编辑区、未保存标记与光标位置
  currentPath.value = ''; text.value = ''; dirty.value = false; line.value = 1; col.value = 1;
  await reloadList();
}

async function openFile(path: string) {
  // 「重新读取」也会走这里：只要有未保存修改就先确认，避免从磁盘重读时悄悄覆盖掉编辑内容
  if (dirty.value && !window.confirm('当前文件有未保存的修改，确定要放弃这些修改并重新读取吗？')) return;
  loadingFile.value = true;
  try {
    const res = await invoke<any>('editor.read', { instance: instanceName.value, path });
    if (!res?.ok) { toast(res?.error || '打开失败', 'error', 4500); return; }
    currentPath.value = res.path || path; text.value = res.text || ''; dirty.value = false;
    updateCaret();
  } catch (e: any) { toast(e.message, 'error'); }
  finally { loadingFile.value = false; }
}

async function save() {
  if (!currentPath.value || saving.value) return;
  saving.value = true;
  try {
    const res = await invoke<any>('editor.save', { instance: instanceName.value, path: currentPath.value, text: text.value });
    if (res?.ok) { dirty.value = false; toast('已保存 ' + currentPath.value, 'ok'); }
    else toast(res?.error || '保存失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { saving.value = false; }
}

function updateCaret() {
  const el = area.value; if (!el) return;
  const pos = el.selectionStart || 0;
  const before = text.value.slice(0, pos);
  const lines = before.split('\n');
  line.value = lines.length; col.value = lines[lines.length - 1].length + 1;
}
function onKey(e: KeyboardEvent) {
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') { e.preventDefault(); save(); return; }
  setTimeout(updateCaret, 0);
}

onMounted(async () => {
  try { const res = await invoke<any>('instances.list'); instances.value = res.instances || []; if (!instanceName.value && instances.value.length) instanceName.value = instances.value[0].name; } catch { /* ignore */ }
  await reloadList();
});
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; flex-wrap: wrap; }
.editor-grid { display: flex; gap: 14px; align-items: flex-start; }
.files { width: 290px; flex: none; padding: 12px; max-height: calc(100vh - 190px); display: flex; flex-direction: column; }
.file-list { display: flex; flex-direction: column; gap: 2px; overflow-y: auto; min-height: 80px; }
.file-row { display: flex; align-items: center; gap: 7px; padding: 6px 7px; border: none; border-radius: 7px; background: transparent; color: var(--text-2); font-size: 12px; cursor: pointer; text-align: left; }
.file-row:hover { background: var(--surface-3); color: var(--text); }
.file-row.on { background: var(--accent-soft); color: var(--accent-text); font-weight: 600; }
.edit { flex: 1; min-width: 0; padding: 12px 14px; display: flex; flex-direction: column; gap: 8px; }
.edit-head { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.file-name { font-size: 13px; font-weight: 600; font-family: var(--mono); }
.code-area { width: 100%; height: calc(100vh - 300px); min-height: 340px; resize: vertical; border: 1px solid var(--border); border-radius: 10px; background: var(--surface-2); color: var(--text); padding: 12px 14px; font-family: var(--mono); font-size: 12.5px; line-height: 1.6; tab-size: 4; white-space: pre; overflow: auto; outline: none; }
.code-area:focus { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.edit-foot { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
@media (max-width: 1000px) { .editor-grid { flex-direction: column; } .files { width: 100%; max-height: 220px; } }
</style>
