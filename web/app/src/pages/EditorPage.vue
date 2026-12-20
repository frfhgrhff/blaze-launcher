<template>
  <div class="page editor">
    <div class="head">
      <div>
        <div class="page-title">文件编辑器</div>
        <div class="page-sub">编辑实例目录里的配置文件与文本文件（options.txt、config/*.json5、.toml、.properties、.mcfunction 等）；也可以打开任意项目文件夹编辑源码并编译 / 发布 .csproj</div>
      </div>
      <div class="row" style="gap: 8px; flex-wrap: wrap">
        <select v-model="instanceName" class="select" style="width: 210px" @change="onInstanceChange">
          <option value="">选择实例 / 项目</option>
          <optgroup v-if="projectToken" label="项目文件夹">
            <option :value="projectToken">{{ projectName }} · 项目</option>
          </optgroup>
          <optgroup label="实例">
            <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }} · {{ i.versionId }}</option>
          </optgroup>
        </select>
        <button class="btn" :disabled="loading" @click="reloadList"><Icon name="refresh" :size="14" /> 刷新文件</button>
        <button class="btn primary" @click="pickProject" title="选择一个任意项目文件夹（含 .csproj / 源码），可以编辑并编译"><Icon name="folder" :size="14" /> 打开项目文件夹…</button>
      </div>
    </div>

    <div class="editor-grid">
      <div class="card files">
        <input v-model="filter" class="input" style="height: 30px; font-size: 12px; margin-bottom: 8px" placeholder="过滤文件名…" />
        <div v-if="langLabel" class="tiny muted" style="margin: -2px 0 6px 2px">语言：{{ langLabel }}</div>
        <div class="file-list">
          <button v-for="f in filteredFiles" :key="f.path" class="file-row" :class="{ on: f.path === currentPath }" :title="f.path" @click="openFile(f.path)">
            <Icon name="terminal" :size="13" />
            <span class="grow ellipsis">{{ f.path }}</span>
            <span class="tiny muted num">{{ fmtSize(f.size) }}</span>
          </button>
          <div v-if="!files.length" class="tiny muted" style="padding: 6px 2px">{{ listError || (instanceName ? '这个目录下没有可编辑的文本文件' : '先选一个实例，或打开项目文件夹') }}</div>
        </div>
      </div>

      <div class="card edit">
        <div class="edit-head">
          <div class="row grow" style="gap: 8px; min-width: 0">
            <span class="file-name ellipsis" :title="currentPath">{{ currentPath || '没有打开文件' }}</span>
            <span v-if="dirty" class="chip warn">未保存</span>
            <span v-if="text.length > HL_LIMIT" class="chip">大文件：已关闭语法高亮</span>
          </div>
          <div class="row" style="gap: 6px">
            <button class="btn sm" :disabled="!currentPath || loadingFile" @click="openFile(currentPath)"><Icon name="refresh" :size="13" /> 重新读取</button>
            <button class="btn sm primary" :disabled="!currentPath || !dirty || saving" @click="save"><Icon name="check" :size="13" /> {{ saving ? '保存中…' : '保存' }} <span class="tiny" style="opacity: .7">Ctrl+S</span></button>
          </div>
        </div>
        <div class="code-wrap" :class="{ plain: !hlEnabled }">
          <pre ref="hl" class="code-hl" aria-hidden="true" v-html="hlHtml"></pre>
          <textarea ref="area" v-model="text" class="code-input" spellcheck="false" wrap="off" :disabled="!currentPath"
                    :placeholder="instanceName ? '从左边选一个文件开始编辑' : '先选一个实例，或打开项目文件夹'"
                    @input="dirty = true; updateCaret()" @keydown="onKey" @scroll="syncScroll" autocomplete="off" autocapitalize="off"></textarea>
        </div>
        <div class="edit-foot tiny muted">
          <span v-if="currentPath">行 {{ line }}，列 {{ col }} · {{ text.length }} 字符</span>
          <span v-else>只列出了常见的文本 / 配置扩展名；二进制文件与超过 1 MB 的文件不会出现在列表里</span>
          <span class="grow"></span>
          <span>语法高亮：C# / JSON / XML / JS / TS / Java / Python / TOML / YAML / properties / SQL 等；超过 {{ Math.round(HL_LIMIT / 1000) }} 万字符自动关闭高亮以保持流畅</span>
        </div>
      </div>
    </div>

    <div v-if="projects.length" class="card build-card">
      <div class="row" style="gap: 8px; flex-wrap: wrap">
        <div class="section-title"><Icon name="cpu" :size="15" /> 编译 / 发布 <span class="tiny muted" style="font-weight: 400">（dotnet build / dotnet publish，需要本机已安装 .NET SDK）</span></div>
        <div class="grow"></div>
        <select v-model="projectSel" class="select" style="width: 260px; height: 30px; font-size: 12px">
          <option v-for="p in projects" :key="p" :value="p">{{ p }}</option>
        </select>
        <button class="btn sm primary" :disabled="building || !projectSel" @click="build(false)"><Icon :name="building ? 'refresh' : 'play'" :size="13" :class="{ spin: building }" /> 编译 (build)</button>
        <button class="btn sm" :disabled="building || !projectSel" @click="build(true)"><Icon name="package" :size="13" /> 发布 (publish -c Release)</button>
      </div>
      <div v-if="dirty" class="tiny" style="margin-top: 6px; color: var(--warn)">当前文件有未保存的修改：编译使用磁盘上的版本，请先保存（Ctrl+S）。</div>
      <div v-if="buildMsg" class="tiny" style="margin-top: 6px" :style="{ color: buildOk ? 'var(--ok)' : 'var(--danger)' }">{{ buildMsg }}</div>
      <pre v-if="buildOut" class="build-out">{{ buildOut }}</pre>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const files = ref<any[]>([]);
const projects = ref<string[]>([]);
const projectSel = ref('');
const projectToken = ref('');
const projectName = ref('');
const filter = ref('');
const currentPath = ref('');
const text = ref('');
const dirty = ref(false);
const loading = ref(false);
const loadingFile = ref(false);
const saving = ref(false);
const listError = ref('');
const area = ref<HTMLTextAreaElement | null>(null);
const hl = ref<HTMLElement | null>(null);
const line = ref(1), col = ref(1);
const building = ref(false);
const buildOut = ref('');
const buildOk = ref<boolean | null>(null);
const buildMsg = ref('');

const HL_LIMIT = 200000;
const filteredFiles = computed(() => {
  const q = filter.value.trim().toLowerCase();
  return q ? files.value.filter((f: any) => f.path.toLowerCase().includes(q)) : files.value;
});
function fmtSize(n: number) { return n >= 1024 ? (n / 1024).toFixed(1) + ' KB' : n + ' B'; }

// ---------------- 语法高亮（轻量词法着色，覆盖常见语言 / 配置格式） ----------------

const KW: Record<string, string> = {
  cs: 'abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly record ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile while yield get set init',
  js: 'async await break case catch class const continue debugger default delete do else export extends finally for from function get if import in instanceof let new of return set static super switch this throw try typeof var void while with yield true false null undefined',
  java: 'abstract assert boolean break byte case catch char class const continue default do double else enum extends final finally float for goto if implements import instanceof int interface long native new package private protected public return short static super switch synchronized this throw throws transient try void volatile while true false null record var',
  py: 'and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return True try while with yield',
  sql: 'select from where and or not null insert into values update set delete create table drop alter add primary key index join left right inner outer on order by group having limit offset as distinct union all case when then else end is in like between exists',
  sh: 'if then else elif fi for do done while case esac function in echo set export cd exit local return true false',
  css: 'important media supports keyframes import font-face',
};
const STRING_LANGS = new Set(['cs', 'js', 'java', 'py', 'sql', 'css', 'sh', 'json']);
function langOf(path: string): string {
  const p = path.toLowerCase();
  if (p.endsWith('.csproj') || p.endsWith('.props') || p.endsWith('.targets')) return 'xml';
  if (p.endsWith('.deps.json')) return 'json';
  const ext = p.includes('.') ? p.slice(p.lastIndexOf('.')) : '';
  const map: Record<string, string> = {
    '.cs': 'cs', '.xaml': 'xml', '.axaml': 'xml', '.xml': 'xml', '.resx': 'xml', '.config': 'xml', '.slnx': 'xml',
    '.html': 'markup', '.htm': 'markup', '.vue': 'markup', '.cshtml': 'markup', '.razor': 'markup',
    '.js': 'js', '.mjs': 'js', '.cjs': 'js', '.jsx': 'js', '.ts': 'js', '.tsx': 'js',
    '.java': 'java', '.py': 'py', '.sql': 'sql', '.json': 'json', '.json5': 'json',
    '.toml': 'toml', '.yml': 'yaml', '.yaml': 'yaml', '.properties': 'props', '.ini': 'props', '.cfg': 'props', '.conf': 'props', '.editorconfig': 'props',
    '.sh': 'sh', '.bat': 'sh', '.cmd': 'sh', '.ps1': 'sh', '.css': 'css', '.scss': 'css',
    '.md': 'md', '.txt': 'plain', '.log': 'plain', '.mcmeta': 'json', '.mcfunction': 'sh', '.lua': 'sh',
  };
  return map[ext] || 'plain';
}
const LANG_LABEL: Record<string, string> = { cs: 'C#', js: 'JavaScript / TypeScript', java: 'Java', py: 'Python', sql: 'SQL', sh: 'Shell / 脚本', css: 'CSS', json: 'JSON', xml: 'XML / XAML / MSBuild', markup: 'HTML / Vue', toml: 'TOML', yaml: 'YAML', props: 'Properties / INI', md: 'Markdown', plain: '' };
const lang = computed(() => langOf(currentPath.value || ''));
const langLabel = computed(() => currentPath.value ? LANG_LABEL[lang.value] || '' : '');
const hlEnabled = computed(() => lang.value !== 'plain' && lang.value !== 'md' && text.value.length <= HL_LIMIT);

function escapeHtml(s: string) { return s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); }

function highlightCode(src: string, l: string): string {
  if (!src) return '';
  if (l === 'plain' || l === 'md') return escapeHtml(src);
  const hasSlashComment = l === 'cs' || l === 'js' || l === 'java';
  const hasHashComment = l === 'py' || l === 'toml' || l === 'yaml' || l === 'props' || l === 'sh';
  const hasHtmlComment = l === 'xml' || l === 'markup';
  const hasBlock = hasSlashComment || l === 'sql' || l === 'css';
  const parts: string[] = [];
  if (hasBlock) parts.push('\\/\\*[\\s\\S]*?\\*\\/');
  if (hasHtmlComment) parts.push('<!--[\\s\\S]*?-->');
  if (hasSlashComment) parts.push('\\/\\/[^\\n]*');
  if (hasHashComment) parts.push('(?:^|\\s)#[^\\n]*');
  if (l === 'sql') parts.push('--[^\\n]*');
  if (l === 'md') parts.push('`[^`]*`');
  if (STRING_LANGS.has(l) || l === 'toml' || l === 'yaml' || l === 'markup' || l === 'xml' || l === 'md') {
    parts.push('@"(?:[^"]|"")*"');
    parts.push('"(?:\\\\.|[^"\\\\\\n])*"');
    parts.push("'(?:\\\\.|[^'\\\\\\n])*'");
    if (l === 'js' || l === 'md' || l === 'sh' || l === 'toml') parts.push('`[^`]*`');
  }
  if (l === 'xml' || l === 'markup') parts.push('</?[A-Za-z_][\\w.:\\-]*|/?>');
  parts.push('\\b0x[0-9a-fA-F]+\\b|\\b\\d+(?:\\.\\d+)?\\b');
  if (l === 'json' || l === 'toml' || l === 'props' || l === 'yaml') parts.push('[A-Za-z_][\\w.\\-]*(?=\\s*[=:])');
  let rx: RegExp;
  try { rx = new RegExp(parts.join('|'), 'gm'); } catch { return escapeHtml(src); }
  const kw = new Set((KW[l] || '').split(' '));
  let out = '', last = 0;
  for (let m = rx.exec(src); m; m = rx.exec(src)) {
    if (!m[0].length) { rx.lastIndex++; continue; }
    out += escapeHtml(src.slice(last, m.index));
    const tk = m[0];
    let cls = '';
    if (tk.startsWith('/*') || tk.startsWith('<!--') || tk.startsWith('//') || tk.startsWith('--') || (hasHashComment && tk.trimStart().startsWith('#'))) cls = 'tk-com';
    else if (tk.startsWith('@"') || tk.startsWith('"') || tk.startsWith("'") || tk.startsWith('`')) cls = 'tk-str';
    else if (tk.startsWith('<') || tk.startsWith('/>') || tk === '>') cls = 'tk-tag';
    else if (/^0x/.test(tk) || /^\d/.test(tk)) cls = 'tk-num';
    else if (kw.has(tk)) cls = 'tk-key';
    else cls = 'tk-attr';
    out += `<span class="${cls}">${escapeHtml(tk)}</span>`;
    last = m.index + tk.length;
  }
  out += escapeHtml(src.slice(last));
  return out;
}
const hlHtml = computed(() => {
  if (text.value.length > HL_LIMIT) return escapeHtml(text.value);
  return highlightCode(text.value, lang.value) + (text.value.endsWith('\n') ? '\n' : '');
});
function syncScroll() {
  const ta = area.value, pre = hl.value;
  if (ta && pre) { pre.scrollTop = ta.scrollTop; pre.scrollLeft = ta.scrollLeft; }
}

// ---------------- 列表 / 打开 / 保存 ----------------

async function pickProject() {
  if (dirty.value && !window.confirm('当前文件有未保存的修改，打开项目文件夹会放弃这些修改，继续吗？')) return;
  try {
    const res = await invoke<any>('editor.projectPick');
    if (!res?.ok) { if (!res?.cancelled) toast(res?.error || '打开失败', 'error', 5000); return; }
    projectToken.value = res.token; projectName.value = res.name;
    instanceName.value = res.token; lastInstance = res.token;
    currentPath.value = ''; text.value = ''; dirty.value = false; line.value = 1; col.value = 1; filter.value = '';
    applyListing(res.listing);
    toast('已打开项目文件夹：' + res.name, 'ok');
  } catch (e: any) { toast(e.message, 'error', 5000); }
}
function applyListing(res: any) {
  files.value = res?.ok ? (res.files || []) : [];
  projects.value = res?.ok ? (res.projects || []) : [];
  listError.value = res?.ok ? '' : (res?.error || '读取失败');
  if (!projects.value.includes(projectSel.value)) projectSel.value = projects.value[0] || '';
}

async function reloadList() {
  if (!instanceName.value) { files.value = []; projects.value = []; listError.value = ''; loading.value = false; return; }
  loading.value = true; listError.value = '';
  try {
    const res = await invoke<any>('editor.list', { instance: instanceName.value });
    applyListing(res);
  } catch (e: any) { listError.value = e.message; files.value = []; projects.value = []; }
  finally { loading.value = false; }
}

let lastInstance = instanceName.value;
async function onInstanceChange() {
  if (instanceName.value === lastInstance) return;
  if (dirty.value && !window.confirm('当前文件有未保存的修改，切换实例 / 项目会放弃这些修改，继续吗？')) {
    instanceName.value = lastInstance;   // 还原下拉框，避免把旧实例的文件保存到新实例目录
    return;
  }
  lastInstance = instanceName.value;
  // 切换实例后旧文件不再适用：清空编辑区、未保存标记与光标位置
  currentPath.value = ''; text.value = ''; dirty.value = false; line.value = 1; col.value = 1;
  buildOut.value = ''; buildMsg.value = ''; buildOk.value = null;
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
    await nextTick(); syncScroll();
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
  if (e.key === 'Tab') {
    // 插入 4 个空格而不是把焦点移走（textarea 默认行为）
    e.preventDefault();
    const el = area.value; if (!el) return;
    const s = el.selectionStart || 0, epos = el.selectionEnd || 0;
    text.value = text.value.slice(0, s) + '    ' + text.value.slice(epos);
    dirty.value = true;
    nextTick(() => { el.selectionStart = el.selectionEnd = s + 4; updateCaret(); });
    return;
  }
  setTimeout(updateCaret, 0);
}

async function build(publish: boolean) {
  if (building.value) return;
  const project = projectSel.value;
  if (!project) { toast('当前目录里没有 .csproj 项目', 'info'); return; }
  if (dirty.value && !window.confirm('当前文件还有未保存的修改，编译使用的是磁盘上的版本。继续吗？')) return;
  building.value = true; buildOk.value = null; buildOut.value = '';
  buildMsg.value = publish ? '正在发布（dotnet publish -c Release）…' : '正在编译（dotnet build）…';
  try {
    const res = await invoke<any>('editor.build', { instance: instanceName.value, project, mode: publish ? 'publish' : 'build' }, 660000);
    buildOut.value = res?.output || res?.error || '';
    buildOk.value = !!res?.ok;
    buildMsg.value = (res?.message || res?.error || (res?.ok ? '完成' : '失败')) + (res?.elapsedMs ? ` · ${(res.elapsedMs / 1000).toFixed(1)} 秒` : '');
    toast(buildMsg.value, res?.ok ? 'ok' : 'error', 5000);
  } catch (e: any) { buildOk.value = false; buildMsg.value = e.message; buildOut.value = e.message; toast(e.message, 'error', 5000); }
  finally { building.value = false; }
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
.code-wrap { position: relative; width: 100%; height: calc(100vh - 330px); min-height: 320px; border: 1px solid var(--border); border-radius: 10px; background: var(--surface-2); overflow: hidden; }
.code-wrap:focus-within { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.code-hl, .code-input {
  position: absolute; inset: 0; margin: 0; padding: 12px 14px; width: 100%; height: 100%;
  font-family: var(--mono); font-size: 12.5px; line-height: 1.6; tab-size: 4; white-space: pre; overflow: auto;
  border: none; outline: none; background: transparent; font-variant-ligatures: none;
}
.code-hl { pointer-events: none; overflow: hidden; color: var(--text); user-select: none; }
.code-input { resize: none; color: transparent; caret-color: var(--text); -webkit-text-fill-color: transparent; overflow: auto; }
.code-input::placeholder { color: var(--text-3); -webkit-text-fill-color: var(--text-3); }
.code-input::selection { background: rgba(59, 130, 246, 0.30); }
:deep(.code-hl .tk-com) { color: #5f8f6a; font-style: italic; }
:deep(.code-hl .tk-str) { color: #b2633a; }
:deep(.code-hl .tk-num) { color: #9b5fc0; }
:deep(.code-hl .tk-key) { color: #2f6fd0; font-weight: 600; }
:deep(.code-hl .tk-attr) { color: #7b5a2b; }
:deep(.code-hl .tk-tag) { color: #2f7f8f; }
[data-theme="dark"] :deep(.code-hl .tk-com) { color: #7fa88b; }
[data-theme="dark"] :deep(.code-hl .tk-str) { color: #e0a878; }
[data-theme="dark"] :deep(.code-hl .tk-num) { color: #d09ce8; }
[data-theme="dark"] :deep(.code-hl .tk-key) { color: #7fb2ff; }
[data-theme="dark"] :deep(.code-hl .tk-attr) { color: #d6c08a; }
[data-theme="dark"] :deep(.code-hl .tk-tag) { color: #7fd0e0; }
.edit-foot { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
.build-card { margin-top: 14px; padding: 12px 16px; margin-bottom: 20px; }
.build-out { margin: 8px 0 0; padding: 10px 12px; border-radius: 9px; background: var(--surface-2); border: 1px solid var(--border); max-height: 220px; overflow: auto; font-family: var(--mono); font-size: 11.5px; line-height: 1.55; white-space: pre-wrap; word-break: break-all; color: var(--text-2); user-select: text; }
@media (max-width: 1000px) { .editor-grid { flex-direction: column; } .files { width: 100%; max-height: 220px; } }
</style>
