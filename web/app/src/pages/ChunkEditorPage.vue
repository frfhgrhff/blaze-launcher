<template>
  <div class="page chunk">
    <div class="head">
      <div>
        <div class="page-title">区块编辑</div>
        <div class="page-sub">左键选中区块 · 右键已选中的区块打开操作菜单 · 所有操作都会真实写入存档（写前自动备份）</div>
      </div>
    </div>

    <div class="card toolbar">
      <label class="ctrl"><span class="tiny muted">实例</span>
        <select v-model="instanceName" class="select" style="width: 170px" @change="onInstanceChange">
          <option value="">选择实例</option>
          <option v-for="i in instances" :key="i.name" :value="i.name">{{ i.displayName || i.name }}</option>
        </select>
      </label>
      <label class="ctrl"><span class="tiny muted">存档</span>
        <select v-model="worldName" class="select" style="width: 200px" @change="load">
          <option value="">选择存档</option>
          <optgroup v-if="importedWorlds.length" label="导入的存档（不依赖实例）">
            <option v-for="w in importedWorlds" :key="w.folder" :value="w.folder">{{ w.name }} · 导入</option>
          </optgroup>
          <optgroup v-if="worlds.length" label="实例里的存档">
            <option v-for="w in worlds" :key="w.folder" :value="w.folder">{{ w.name }} · {{ w.version || '' }}</option>
          </optgroup>
        </select>
      </label>
      <button class="btn" :disabled="loading || busy" title="直接选一个存档文件夹（含 level.dat），不需要对应的版本已安装" @click="importWorld"><Icon name="folder" :size="14" /> 导入存档…</button>
      <label class="ctrl"><span class="tiny muted">维度</span>
        <select v-model.number="dim" class="select" @change="load">
          <option :value="0">主世界</option>
          <option :value="-1">下界</option>
          <option :value="1">末地</option>
        </select>
      </label>
      <label class="ctrl"><span class="tiny muted">Y 范围</span>
        <div class="row" style="gap: 4px">
          <input v-model.number="yMin" class="input num" style="width: 68px" type="number" />
          <span class="muted">~</span>
          <input v-model.number="yMax" class="input num" style="width: 68px" type="number" />
        </div>
      </label>
      <div class="grow"></div>
      <button class="btn" :disabled="!worldName || loading" @click="load"><Icon name="refresh" :size="14" :class="{ spin: loading }" /> 刷新</button>
      <button class="btn" :disabled="!canUndo || busy" @click="undo"><Icon name="undo" :size="14" /> 撤销</button>
    </div>

    <div v-if="!worldName && !loading" class="empty card" style="margin-top: 12px">
      <div class="empty-icon"><Icon name="layers" :size="20" /></div>
      <div class="empty-title">先选一个存档，或直接导入存档文件夹</div>
      <div class="tiny">编辑的是存档 region/*.mca 里真实存在的区块。可以选实例里的存档，也可以点「导入存档…」直接打开任意 Java 版存档（不需要对应的版本已安装）。</div>
    </div>

    <div v-else class="editor">
      <div class="card map-card">
        <div class="map-toolbar">
          <span class="tiny muted">已加载 <b class="num">{{ chunks.length }}</b> 个区块</span>
          <span class="tiny muted">叠加层</span>
          <select v-model="overlay" class="select ov-select" title="地图着色方式（参考 MCA Selector 的叠加层）" @change="draw">
            <option v-for="o in overlayOptions" :key="o.key" :value="o.key">{{ o.label }}</option>
          </select>
          <span v-if="overlay !== 'surface' && overlay !== 'status'" class="ov-legend tiny muted" :title="overlayLegendTitle"><span class="ov-bar"></span>低 → 高</span>
          <span class="tiny muted">缩放</span>
          <button class="btn sm" @click="zoomBy(1.25)"><Icon name="plus" :size="13" /></button>
          <button class="btn sm" @click="zoomBy(0.8)"><Icon name="minus" :size="13" /></button>
          <button class="btn sm" @click="fitView">适应窗口</button>
          <span class="tiny muted">滚轮缩放 · 中键或空白处拖动平移 · 左键拖动框选</span>
          <div class="grow"></div>
          <span v-if="busy" class="chip accent"><Icon name="refresh" :size="12" class="spin" /> {{ busyText }}</span>
        </div>
        <div class="canvas-wrap" ref="wrap" @contextmenu.prevent>
          <canvas ref="canvas" @mousedown="onDown" @mousemove="onMove" @mouseup="onUp" @mouseleave="onLeave" @wheel.prevent="onWheel"></canvas>
          <div v-if="loading" class="map-overlay"><Icon name="refresh" :size="16" class="spin" /> 正在读取区块…</div>
          <div v-else-if="loadError" class="map-overlay error">{{ loadError }}</div>
          <div v-else-if="!chunks.length" class="map-overlay">这个维度还没有生成过区块</div>
        </div>
        <div class="map-foot tiny muted">
          <span v-if="hoverChunk">X {{ hoverChunk.x }} · Z {{ hoverChunk.z }}（方块 X {{ hoverChunk.x * 16 }}–{{ hoverChunk.x * 16 + 15 }}, Z {{ hoverChunk.z * 16 }}–{{ hoverChunk.z * 16 + 15 }}）</span>
          <span v-else>把鼠标移到区块上查看坐标</span>
          <span class="grow"></span>
          <span v-if="selection.size">已选 <b class="num">{{ selection.size }}</b> 个区块</span>
          <span v-if="clipboard" class="chip accent">剪贴板：{{ clipboard.count }} 个区块（{{ clipboard.sizeX }}×{{ clipboard.sizeZ }}）</span>
        </div>
      </div>

      <aside class="side">
        <div class="card side-card">
          <div class="section-title"><Icon name="mouse-pointer" :size="15" /> 操作</div>
          <div class="help-list tiny muted">
            <div><b>左键点击</b> 选中区块；按住左键拖动可框选多个。</div>
            <div><b>右键已选中区块</b> 打开菜单：重新生成 / 替换为空气 / 复制 / 剪切 / 粘贴。</div>
            <div>操作会写入存档的 region/*.mca，写前自动备份到存档目录。</div>
          </div>
          <div class="row wrap" style="margin-top: 10px; gap: 6px">
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('regen')"><Icon name="refresh" :size="13" /> 重新生成</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('air')"><Icon name="wind" :size="13" /> 替换为空气</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('copy')"><Icon name="copy" :size="13" /> 复制</button>
            <button class="btn sm" :disabled="!selection.size || busy" @click="op('cut')"><Icon name="scissors" :size="13" /> 剪切</button>
            <button class="btn sm" :disabled="!clipboard || busy" @click="op('paste')"><Icon name="clipboard" :size="13" /> 粘贴到选区中心</button>
          </div>
          <div class="row" style="margin-top: 10px; gap: 6px; align-items: center">
            <span class="tiny muted">粘贴时</span>
            <select v-model="pasteTransform" class="select" style="height: 28px; font-size: 12px; flex: 1" title="旋转 / 镜像后粘贴（MCA Selector 同款能力）">
              <option v-for="t in transformOptions" :key="t.key" :value="t.key">{{ t.label }}</option>
            </select>
          </div>
          <div class="tiny muted" style="margin-top: 6px; line-height: 1.6">右键区块 →「粘贴到此处」也按这里的旋转 / 镜像方式粘贴。旋转支持 1.16+ 区块格式；方块朝向属性不旋转，光照由游戏重算。</div>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="layers" :size="15" /> 选区</div>
          <div class="row wrap" style="margin-top: 10px; gap: 6px">
            <button class="btn sm" :disabled="!chunks.length || busy" @click="selectAll">全选</button>
            <button class="btn sm" :disabled="!chunks.length || busy" @click="invertSelection">反选</button>
            <button class="btn sm" :disabled="!selection.size" @click="clearSelection">清空</button>
            <button class="btn sm" :disabled="!selection.size" @click="exportSelection" title="把选区坐标导出为 CSV（每行 x,z），可用于备份 / 在别处复用"><Icon name="download" :size="13" /> 导出 CSV</button>
            <button class="btn sm" @click="importSelection" title="从 CSV 读取坐标并选中当前存档里存在的区块"><Icon name="folder" :size="13" /> 导入 CSV</button>
          </div>
          <div class="tiny muted" style="margin-top: 8px">已选 <b class="num">{{ selection.size }}</b> 个 · 图上共 {{ chunks.length }} 个。<span v-if="clipboard">剪贴板 {{ clipboard.count }} 个（{{ clipboard.sizeX }}×{{ clipboard.sizeZ }}）。</span></div>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="search" :size="15" /> 分析选区 <span class="tiny muted" style="font-weight: 400">（真实存档数据 · 只读）</span></div>
          <div class="tiny muted" style="margin: 6px 0 8px; line-height: 1.65">读取所选区块的 NBT：统计<b>矿石方块</b>数量、<b>箱子等容器</b>及战利品表 / 物品、实体与方块实体数量。不会修改存档。</div>
          <button class="btn sm primary" :disabled="!selection.size || busy || areaBusy" @click="analyzeArea"><Icon :name="areaBusy ? 'refresh' : 'search'" :size="13" :class="{ spin: areaBusy }" /> {{ areaBusy ? '正在读取区块 NBT…' : '分析矿石与战利品' }}</button>
          <div v-if="areaResult" class="ana-result">
            <div class="tiny muted" style="margin-top: 8px">扫描 {{ areaResult.scanned }} 个区块<span v-if="areaResult.missing">（{{ areaResult.missing }} 个无数据）</span> · 矿石方块 <b class="num">{{ areaResult.oresTotal }}</b> · 容器 <b class="num">{{ areaResult.containerCount }}</b> · 实体 {{ areaResult.entityCount }} / 方块实体 {{ areaResult.blockEntityCount }}</div>
            <div v-if="areaResult.ores?.length" class="ana-chips">
              <span v-for="o in areaResult.ores" :key="o.id" class="chip">{{ o.id }} × {{ o.count }}</span>
            </div>
            <div v-else class="tiny muted" style="margin-top: 6px">这些区块里没有发现矿石方块（可能未生成 / 被替换过）。</div>
            <template v-if="areaResult.containers?.length">
              <div class="tiny muted" style="margin-top: 8px"><b>容器 / 战利品</b>（显示前 {{ Math.min(10, areaResult.containers.length) }} 个）</div>
              <div class="ana-cont">
                <div v-for="(ct, i) in areaResult.containers.slice(0, 10)" :key="i" class="ana-cont-row">
                  <b>{{ ct.id }}</b> @ ({{ ct.x }}, {{ ct.y }}, {{ ct.z }})
                  <span v-if="ct.lootTable"> · 战利品表 <span class="mono">{{ ct.lootTable }}</span></span>
                  <span v-if="ct.items?.length"> · 物品：{{ ct.items.map((it: any) => it.id + ' ×' + it.count).join('、') }}</span>
                  <span v-if="!ct.lootTable && !ct.items?.length"> · 空容器</span>
                </div>
              </div>
            </template>
          </div>
        </div>
        <div class="card side-card">
          <div class="section-title"><Icon name="search" :size="15" /> 筛选区块 <span class="tiny muted" style="font-weight: 400">（MCA Selector 条件筛选）</span></div>
          <div class="tiny muted" style="margin: 6px 0 8px; line-height: 1.65">按条件找出匹配的区块：可选出来批量操作 / 删除（删除后下次进游戏按种子重新生成）。</div>
          <div v-for="(c, i) in criteria" :key="i" class="crit-row">
            <select v-model="c.type" class="select crit-type" @change="onCritTypeChange(c)">
              <option v-for="t in critTypes" :key="t.type" :value="t.type">{{ t.label }}</option>
            </select>
            <select v-if="critOps(c.type).length > 1" v-model="c.op" class="select crit-op">
              <option v-for="o in critOps(c.type)" :key="o.v" :value="o.v">{{ o.label }}</option>
            </select>
            <input v-model="c.value" class="input crit-val" :placeholder="critPlaceholder(c.type)" @keyup.enter="filterSelect('replace')" />
            <button class="icon-btn" title="删除这条条件" @click="criteria.splice(i, 1)"><Icon name="x" :size="14" /></button>
          </div>
          <div v-if="!criteria.length" class="tiny muted" style="padding: 4px 0 8px">还没有条件，点下面的「+ 添加条件」。</div>
          <div class="row wrap" style="gap: 6px; margin-top: 8px; align-items: center">
            <button class="btn sm" @click="addCrit()"><Icon name="plus" :size="13" /> 添加条件</button>
            <select v-model="filterMatch" class="select" style="height: 28px; font-size: 12px" title="多条条件之间的关系">
              <option value="all">全部满足 (AND)</option>
              <option value="any">任一满足 (OR)</option>
            </select>
            <label class="tiny muted row" style="gap: 4px; cursor: pointer"><input type="checkbox" v-model="filterScopeSelection" /> 只在当前选区内找</label>
          </div>
          <div class="row wrap" style="gap: 6px; margin-top: 8px">
            <button class="btn sm primary" :disabled="filtering || busy || !criteria.length" @click="filterSelect('replace')"><Icon :name="filtering ? 'refresh' : 'search'" :size="13" :class="{ spin: filtering }" /> 选中匹配</button>
            <button class="btn sm" :disabled="filtering || busy || !criteria.length" @click="filterSelect('add')">追加到选区</button>
            <button class="btn sm" :disabled="filtering || busy || !criteria.length" @click="filterSelect('subtract')">从选区移除</button>
            <button class="btn sm danger" :disabled="filtering || busy || !criteria.length || !chunks.length" @click="filterSelect('delete')"><Icon name="trash" :size="13" /> 删除匹配区块</button>
          </div>
          <div v-if="filterResult" class="tiny" style="margin-top: 8px; color: var(--text-2)">{{ filterResult }}</div>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="sliders" :size="15" /> 修改字段 <span class="tiny muted" style="font-weight: 400">（MCA Selector「更改字段」）</span></div>
          <div class="tiny muted" style="margin: 6px 0 8px; line-height: 1.65">对选中的 <b class="num">{{ selection.size }}</b> 个区块应用，写前自动备份、可撤销。只改区块 NBT，不碰区块以外的数据。</div>
          <div class="crit-row">
            <select v-model="tfField" class="select crit-type" style="flex: 2">
              <option v-for="f in tfFields" :key="f.key" :value="f.key">{{ f.label }}</option>
            </select>
          </div>
          <div v-if="tfField === 'replaceBlocks'" class="crit-row">
            <input v-model="tfFrom" class="input crit-val" placeholder="被替换：minecraft:dirt" />
            <input v-model="tfTo" class="input crit-val" placeholder="替换成：minecraft:stone" />
          </div>
          <div v-else-if="tfField === 'setBiome'" class="crit-row"><input v-model="tfValue" class="input crit-val" placeholder="群系 id：minecraft:plains" /></div>
          <div v-else-if="tfField === 'setStatus'" class="crit-row"><input v-model="tfValue" class="input crit-val" placeholder="状态：full 或 minecraft:full" /></div>
          <div v-else-if="tfField === 'deleteStructures'" class="crit-row"><input v-model="tfValue" class="input crit-val" placeholder="结构 id 或通配符：minecraft:village_* / 留空＝全部结构数据" /></div>
          <div v-else-if="['inhabitedTime','lastUpdate','dataVersion'].includes(tfField)" class="crit-row"><input v-model="tfValue" class="input crit-val" :placeholder="tfHint(tfField)" /></div>
          <div v-else-if="tfField === 'deleteSections'" class="tiny muted" style="margin-top: 2px">按工具栏上的 Y 范围 {{ yMin }} ~ {{ yMax }} 删除包含在内的 section（直接移除，不是替换成空气）。</div>
          <div v-else class="tiny muted" style="line-height: 1.6">{{ tfHint(tfField) }}</div>
          <button class="btn sm primary" style="margin-top: 8px" :disabled="!selection.size || busy" @click="applyTransform"><Icon :name="busy ? 'refresh' : 'check'" :size="13" :class="{ spin: busy }" /> 应用到选中的 {{ selection.size }} 个区块</button>
        </div>

        <div class="card side-card">
          <div class="section-title"><Icon name="info" :size="15" /> 说明</div>
          <div class="help-list tiny muted">
            <div><b>重新生成</b>：整列（Y -64~319）时删除区块，下次进游戏按种子重新生成；Y 段不完整时只清空该段。</div>
            <div><b>替换为空气</b>：保留区块本身，把方块清成空气（整列时自动保留区块，不会删掉）。</div>
            <div><b>复制 / 剪切 / 粘贴</b>：只处理 Y 范围内的 section；粘贴以右键点的区块为锚点。</div>
          </div>
        </div>

        <div v-if="lastMessage" class="card side-card last-msg">
          <div class="section-title"><Icon name="check" :size="15" /> 上次操作</div>
          <div class="tiny" style="margin-top: 6px; line-height: 1.65">{{ lastMessage }}</div>
        </div>
      </aside>
    </div>

    <!-- 右键菜单 -->
    <Teleport to="body">
      <Transition name="fade">
        <div v-if="menu.open" class="ctx-menu card raised" :style="{ left: menu.x + 'px', top: menu.y + 'px' }" @mousedown.stop>
          <div class="ctx-title tiny muted">已选中 {{ selection.size }} 个区块 · X {{ menu.chunkX }} Z {{ menu.chunkZ }}</div>
          <button class="ctx-item" @click="op('regen')"><Icon name="refresh" :size="15" /> 重新生成</button>
          <button class="ctx-item" @click="op('air')"><Icon name="wind" :size="15" /> 替换为空气</button>
          <div class="ctx-sep"></div>
          <button class="ctx-item" @click="op('copy')"><Icon name="copy" :size="15" /> 复制</button>
          <button class="ctx-item" @click="op('cut')"><Icon name="scissors" :size="15" /> 剪切</button>
          <button class="ctx-item" :disabled="!clipboard" @click="op('paste')"><Icon name="clipboard" :size="15" /> 粘贴到此处</button>
          <div class="ctx-sep"></div>
          <button class="ctx-item" :disabled="!canUndo" @click="undo"><Icon name="undo" :size="15" /> 撤销上一步</button>
        </div>
      </Transition>
    </Teleport>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, watch } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { state, toast } from '../store';

const instances = ref<any[]>([]);
const instanceName = ref(state.info?.selectedInstance || '');
const worlds = ref<any[]>([]);
const importedWorlds = ref<any[]>([]);
const worldName = ref('');
const dim = ref(0);
const yMin = ref(-64);
const yMax = ref(319);

const chunks = ref<any[]>([]);
const chunkMap = new Map<string, any>();
const bounds = ref({ minX: 0, maxX: 0, minZ: 0, maxZ: 0 });
const canUndo = ref(false);
const undoDepth = ref(0);
const loading = ref(false);
const loadError = ref('');
const busy = ref(false);
const busyText = ref('');
const lastMessage = ref('');
const areaBusy = ref(false);
const areaResult = ref<any>(null);
const clipboard = ref<any>(null);
const selection = reactive(new Set<string>());
const hoverChunk = ref<any>(null);

// ---------------- 叠加层（MCA Selector 风格：按指标给区块着色） ----------------

const overlayOptions = [
  { key: 'surface', label: '地表方块' },
  { key: 'inhabited', label: '栖息时间' },
  { key: 'lastUpdate', label: '最后更新' },
  { key: 'entities', label: '实体数量' },
  { key: 'blockEntities', label: '方块实体数量' },
  { key: 'dataVersion', label: '数据版本' },
  { key: 'status', label: '生成状态' },
  { key: 'selection', label: '仅选区高亮' },
];
const overlay = ref('surface');
const overlayStats = computed(() => {
  let maxInh = 1, maxLU = 1, maxEnt = 1, maxBE = 1, minDV = Infinity, maxDV = -Infinity;
  for (const c of chunks.value) {
    if ((c.inhabited || 0) > maxInh) maxInh = c.inhabited;
    if ((c.lastUpdate || 0) > maxLU) maxLU = c.lastUpdate;
    if ((c.entities || 0) > maxEnt) maxEnt = c.entities;
    if ((c.blockEntities || 0) > maxBE) maxBE = c.blockEntities;
    const dv = c.dataVersion || 0;
    if (dv < minDV) minDV = dv;
    if (dv > maxDV) maxDV = dv;
  }
  if (!isFinite(minDV)) { minDV = 0; maxDV = 0; }
  return { maxInh, maxLU, maxEnt, maxBE, minDV, maxDV };
});
const overlayLegendTitle = computed(() => {
  const s = overlayStats.value;
  if (overlay.value === 'inhabited') return `栖息时间（tick）：0 ~ ${s.maxInh}`;
  if (overlay.value === 'lastUpdate') return `最后更新（游戏刻）：0 ~ ${s.maxLU}`;
  if (overlay.value === 'entities') return `实体数量：0 ~ ${s.maxEnt}`;
  if (overlay.value === 'blockEntities') return `方块实体数量：0 ~ ${s.maxBE}`;
  if (overlay.value === 'dataVersion') return `数据版本：${s.minDV} ~ ${s.maxDV}`;
  return '';
});
function heat(t: number): string {
  t = Math.max(0, Math.min(1, t));
  const stops = [[43, 74, 160], [40, 160, 170], [90, 180, 90], [230, 200, 60], [210, 70, 50]];
  const pos = t * (stops.length - 1);
  const i = Math.min(stops.length - 2, Math.floor(pos));
  const f = pos - i;
  const r = Math.round(stops[i][0] + (stops[i + 1][0] - stops[i][0]) * f);
  const g = Math.round(stops[i][1] + (stops[i + 1][1] - stops[i][1]) * f);
  const b = Math.round(stops[i][2] + (stops[i + 1][2] - stops[i][2]) * f);
  return `rgb(${r},${g},${b})`;
}
function logNorm(v: number, max: number) { return max <= 0 ? 0 : Math.log10(1 + Math.max(0, v)) / Math.log10(1 + max); }
function overlayColor(c: any): string {
  const mode = overlay.value;
  if (mode === 'selection') return selection.has(key(c.x, c.z)) ? '#3b82f6' : '#c9d1db';
  if (mode === 'inhabited') return heat(logNorm(c.inhabited || 0, overlayStats.value.maxInh));
  if (mode === 'lastUpdate') return heat(logNorm(c.lastUpdate || 0, overlayStats.value.maxLU));
  if (mode === 'entities') return heat(logNorm(c.entities || 0, overlayStats.value.maxEnt));
  if (mode === 'blockEntities') return heat(logNorm(c.blockEntities || 0, overlayStats.value.maxBE));
  if (mode === 'dataVersion') {
    const s = overlayStats.value;
    return s.maxDV <= s.minDV ? heat(0.6) : heat((((c.dataVersion || 0) - s.minDV) / (s.maxDV - s.minDV)));
  }
  if (mode === 'status') {
    const st = (c.status || '').replace('minecraft:', '');
    if (st === 'full') return 'rgb(84,160,110)';
    if (st === 'empty') return 'rgb(150,150,150)';
    if (st === 'structure_starts') return 'rgb(214,160,70)';
    return 'rgb(110,140,190)';
  }
  const argb = (c.color >>> 0);
  return `rgb(${(argb >> 16) & 255},${(argb >> 8) & 255},${argb & 255})`;
}

// ---------------- 筛选 / 字段修改 / 选区工具 ----------------

type Crit = { type: string; op: string; value: string };
const criteria = ref<Crit[]>([]);
const filterMatch = ref<'all' | 'any'>('all');
const filterScopeSelection = ref(false);
const filtering = ref(false);
const filterResult = ref('');
const critTypes = [
  { type: 'block', label: '含有方块' },
  { type: 'structure', label: '含有结构' },
  { type: 'biome', label: '含有群系' },
  { type: 'status', label: '生成状态' },
  { type: 'inhabited', label: '栖息时间 (tick)' },
  { type: 'lastUpdate', label: '最后更新 (tick)' },
  { type: 'dataVersion', label: '数据版本' },
  { type: 'entities', label: '实体数量' },
  { type: 'blockEntities', label: '方块实体数量' },
  { type: 'coords', label: '坐标范围 X1,X2,Z1,Z2' },
  { type: 'radius', label: '圆形范围 中心X,中心Z,半径' },
];
const NUMERIC_CRIT = ['inhabited', 'lastUpdate', 'dataVersion', 'entities', 'blockEntities'];
function critOps(type: string): { v: string; label: string }[] {
  if (type === 'coords' || type === 'radius') return [{ v: '=', label: '在范围内' }];
  if (NUMERIC_CRIT.includes(type)) return [{ v: '>=', label: '≥' }, { v: '<=', label: '≤' }, { v: '>', label: '>' }, { v: '<', label: '<' }, { v: '=', label: '=' }, { v: '!=', label: '≠' }];
  if (type === 'status') return [{ v: '=', label: '等于' }, { v: '!=', label: '不等于' }, { v: 'contains', label: '包含' }];
  return [{ v: 'contains', label: '含有' }, { v: '!contains', label: '不含' }];
}
function critPlaceholder(type: string): string {
  switch (type) {
    case 'block': return 'minecraft:diamond_block / stone / oak_log';
    case 'structure': return 'village / fortress / 或完整 id';
    case 'biome': return 'minecraft:plains';
    case 'status': return 'full / structure_starts / light';
    case 'inhabited': return '例如 1000';
    case 'lastUpdate': return '例如 100000';
    case 'dataVersion': return '例如 3955';
    case 'entities': return '例如 5';
    case 'blockEntities': return '例如 20';
    case 'coords': return '-10,10,-10,10（区块坐标 minX,maxX,minZ,maxZ）';
    case 'radius': return '0,0,20（中心区块 X,中心区块 Z,半径(区块)）';
    default: return '值';
  }
}
function defaultOp(type: string) { return NUMERIC_CRIT.includes(type) ? '>=' : (type === 'status' ? '=' : (type === 'coords' || type === 'radius' ? '=' : 'contains')); }
function addCrit(type = 'block') { criteria.value.push({ type, op: defaultOp(type), value: '' }); }
function onCritTypeChange(c: Crit) { c.op = defaultOp(c.type); c.value = ''; }

const tfField = ref('replaceBlocks');
const tfValue = ref('');
const tfFrom = ref('');
const tfTo = ref('');
const tfFields = [
  { key: 'replaceBlocks', label: '替换方块（按方块 id）' },
  { key: 'deleteEntities', label: '删除实体' },
  { key: 'deleteBlockEntities', label: '删除方块实体（箱子/熔炉/告示牌等数据）' },
  { key: 'deleteStructures', label: '删除结构数据（starts + References）' },
  { key: 'deleteSections', label: '删除 Y 段 section' },
  { key: 'setBiome', label: '设置群系' },
  { key: 'setStatus', label: '设置生成状态' },
  { key: 'fixStatus', label: '修复状态（empty → full）' },
  { key: 'inhabitedTime', label: '设置栖息时间 (tick)' },
  { key: 'lastUpdate', label: '设置最后更新时间 (tick)' },
  { key: 'dataVersion', label: '设置数据版本' },
  { key: 'preventRetrogen', label: '阻止追溯生成（preventRetrogen）' },
  { key: 'forceBlend', label: '强制混合（ForceBlend）' },
  { key: 'fixHeightmaps', label: '清除高度图（由游戏重新计算）' },
];
function tfHint(key: string): string {
  switch (key) {
    case 'inhabitedTime': return '栖息时间（tick 整数），例如 0 或 72000';
    case 'lastUpdate': return '最后更新（游戏刻，长整数），例如 0';
    case 'dataVersion': return '数据版本号（整数），例如 3955（1.21.1）';
    case 'deleteEntities': return '清空区块里的 entities 列表（不会动箱子等方块实体——那是下面单独一项）。';
    case 'deleteBlockEntities': return '清空 block_entities / TileEntities（箱子、熔炉、告示牌等方块实体的数据）。';
    case 'deleteStructures': return '删除区块结构数据；支持通配符 * 和前缀（minecraft:village → 所有村庄变体），留空删除全部。';
    case 'fixStatus': return 'Status 为 empty 但已有 section 的区块改成 full。';
    case 'preventRetrogen': return '去掉 below_zero_retrogen 并把 Status 置为 full（防止旧区块被重新生成）。';
    case 'forceBlend': return '写 blending_data(min_section,max_section) 并清除高度图 / isLightOn（对齐 MCA 1.18 实现；1.21.5+ 已不使用 blending_data，可能无效）。';
    case 'fixHeightmaps': return '删除 Heightmaps 让游戏下次加载时按方块重新计算（与 MCA 重新计算高度图的最终效果一致）。';
    default: return '';
  }
}
const pasteTransform = ref('none');
const transformOptions = [
  { key: 'none', label: '原样粘贴' },
  { key: 'rot90', label: '顺时针旋转 90°' },
  { key: 'rot180', label: '旋转 180°' },
  { key: 'rot270', label: '顺时针旋转 270°' },
  { key: 'mirrorX', label: '水平镜像（左右翻转）' },
  { key: 'mirrorZ', label: '垂直镜像（上下翻转）' },
];

const canvas = ref<HTMLCanvasElement | null>(null);
const wrap = ref<HTMLElement | null>(null);

// 视图变换：每区块像素 + 平移
let cell = 10;
let panX = 0, panY = 0;
let dpr = window.devicePixelRatio || 1;

// 交互状态
type DragMode = 'none' | 'select' | 'pan';
let dragMode: DragMode = 'none';
let dragStart = { x: 0, y: 0, cx: 0, cz: 0 };
let dragAnchor: { x: number; z: number } | null = null;
let panStart = { x: 0, y: 0 };
let moved = false;

const menu = reactive({ open: false, x: 0, y: 0, chunkX: 0, chunkZ: 0 });

function key(x: number, z: number) { return x + ',' + z; }
function chunkAt(cx: number, cz: number) { return chunkMap.get(key(cx, cz)); }

function setChunks(list: any[]) {
  chunks.value = list || [];
  chunkMap.clear();
  for (const c of chunks.value) chunkMap.set(key(c.x, c.z), c);
  if (chunks.value.length) {
    // 逐项求最值：Math.min(...xs) 在 10 万级区块的大世界上会超出调用栈参数上限
    let minX = Infinity, maxX = -Infinity, minZ = Infinity, maxZ = -Infinity;
    for (const c of chunks.value) {
      if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x;
      if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
    }
    bounds.value = { minX, maxX, minZ, maxZ };
  }
  draw();
}

// ---------------- 绘制 ----------------

function resizeCanvas() {
  const el = canvas.value, w = wrap.value;
  if (!el || !w) return;
  dpr = window.devicePixelRatio || 1;
  const rect = w.getBoundingClientRect();
  el.width = Math.max(1, Math.round(rect.width * dpr));
  el.height = Math.max(1, Math.round(rect.height * dpr));
  el.style.width = rect.width + 'px';
  el.style.height = rect.height + 'px';
  draw();
}

function fitView() {
  const w = wrap.value;
  if (!w || !chunks.value.length) return;
  const rect = w.getBoundingClientRect();
  const cols = bounds.value.maxX - bounds.value.minX + 1;
  const rows = bounds.value.maxZ - bounds.value.minZ + 1;
  cell = Math.max(1.5, Math.min((rect.width - 20) / cols, (rect.height - 20) / rows, 26));
  panX = Math.round((rect.width - cols * cell) / 2);
  panY = Math.round((rect.height - rows * cell) / 2);
  draw();
}

function zoomBy(f: number) {
  const w = wrap.value; if (!w) return;
  const rect = w.getBoundingClientRect();
  const cx = rect.width / 2, cy = rect.height / 2;
  const beforeX = (cx - panX) / cell, beforeY = (cy - panY) / cell;
  cell = Math.max(0.8, Math.min(cell * f, 48));
  panX = cx - beforeX * cell;
  panY = cy - beforeY * cell;
  draw();
}

function draw() {
  const el = canvas.value;
  if (!el) return;
  const ctx = el.getContext('2d');
  if (!ctx) return;
  const W = el.width, H = el.height;
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.clearRect(0, 0, W, H);
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

  const cssW = el.width / dpr, cssH = el.height / dpr;
  // 背景
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue('--surface-2').trim() || '#f6f8fa';
  ctx.fillRect(0, 0, cssW, cssH);

  if (!chunks.value.length) return;

  // 只画可见范围内的区块
  const minCx = Math.floor((0 - panX) / cell) + bounds.value.minX;
  const maxCx = Math.ceil((cssW - panX) / cell) + bounds.value.minX;
  const minCz = Math.floor((0 - panY) / cell) + bounds.value.minZ;
  const maxCz = Math.ceil((cssH - panY) / cell) + bounds.value.minZ;

  const size = Math.max(cell, 0.8);
  for (let cz = Math.max(minCz, bounds.value.minZ); cz <= Math.min(maxCz, bounds.value.maxZ); cz++) {
    for (let cx = Math.max(minCx, bounds.value.minX); cx <= Math.min(maxCx, bounds.value.maxX); cx++) {
      const c = chunkMap.get(key(cx, cz));
      if (!c) continue;
      ctx.fillStyle = overlayColor(c);
      const sx = panX + (cx - bounds.value.minX) * cell;
      const sy = panY + (cz - bounds.value.minZ) * cell;
      ctx.fillRect(sx, sy, Math.ceil(size) + 0.4, Math.ceil(size) + 0.4);
    }
  }

  // 网格线（放大时才画，避免糊成一片）
  if (cell >= 7) {
    ctx.strokeStyle = 'rgba(0,0,0,0.16)';
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let cx = Math.max(minCx, bounds.value.minX); cx <= Math.min(maxCx, bounds.value.maxX) + 1; cx++) {
      const sx = Math.round(panX + (cx - bounds.value.minX) * cell) + 0.5;
      ctx.moveTo(sx, Math.max(0, panY)); ctx.lineTo(sx, Math.min(cssH, panY + (bounds.value.maxZ - bounds.value.minZ + 1) * cell));
    }
    for (let cz = Math.max(minCz, bounds.value.minZ); cz <= Math.min(maxCz, bounds.value.maxZ) + 1; cz++) {
      const sy = Math.round(panY + (cz - bounds.value.minZ) * cell) + 0.5;
      ctx.moveTo(Math.max(0, panX), sy); ctx.lineTo(Math.min(cssW, panX + (bounds.value.maxX - bounds.value.minX + 1) * cell), sy);
    }
    ctx.stroke();
  }

  // 已选区块
  if (selection.size) {
    ctx.fillStyle = 'rgba(59,130,246,0.28)';
    ctx.strokeStyle = '#3b82f6';
    ctx.lineWidth = 1.5;
    for (const k of selection) {
      const [sx0, sz0] = k.split(',').map(Number);
      const sx = panX + (sx0 - bounds.value.minX) * cell;
      const sy = panY + (sz0 - bounds.value.minZ) * cell;
      ctx.fillRect(sx, sy, size, size);
      ctx.strokeRect(sx + 0.75, sy + 0.75, Math.max(1, size - 1.5), Math.max(1, size - 1.5));
    }
  }

  // 悬停
  if (hoverChunk.value) {
    const h = hoverChunk.value;
    ctx.strokeStyle = 'rgba(255,255,255,0.9)';
    ctx.lineWidth = 1.5;
    ctx.strokeRect(panX + (h.x - bounds.value.minX) * cell + 0.75, panY + (h.z - bounds.value.minZ) * cell + 0.75, Math.max(1, size - 1.5), Math.max(1, size - 1.5));
  }
}

// ---------------- 鼠标交互 ----------------

function localPos(ev: MouseEvent) {
  const r = wrap.value!.getBoundingClientRect();
  return { x: ev.clientX - r.left, y: ev.clientY - r.top };
}
function chunkAtScreen(px: number, py: number) {
  const cx = bounds.value.minX + Math.floor((px - panX) / cell);
  const cz = bounds.value.minZ + Math.floor((py - panY) / cell);
  return { x: cx, z: cz };
}

function onWheel(ev: WheelEvent) {
  const p = localPos(ev);
  const beforeX = (p.x - panX) / cell, beforeY = (p.y - panY) / cell;
  cell = Math.max(0.8, Math.min(cell * (ev.deltaY < 0 ? 1.15 : 0.87), 48));
  panX = p.x - beforeX * cell;
  panY = p.y - beforeY * cell;
  draw();
}

function onDown(ev: MouseEvent) {
  if (loading.value) return;
  menu.open = false;
  const p = localPos(ev);

  if (ev.button === 1) {
    ev.preventDefault();
    dragMode = 'pan'; panStart = { x: p.x - panX, y: p.y - panY };
    window.addEventListener('mousemove', onWindowMove);
    window.addEventListener('mouseup', onWindowUp);
    return;
  }

  if (ev.button === 2) {
    // 右键：如果点在未选中的区块上，先把它选中，再弹出菜单
    const c = chunkAtScreen(p.x, p.y);
    if (chunkAt(c.x, c.z)) {
      if (!selection.has(key(c.x, c.z))) { selection.clear(); selection.add(key(c.x, c.z)); }
      menu.chunkX = c.x; menu.chunkZ = c.z;
      menu.x = ev.clientX; menu.y = ev.clientY;
      menu.open = true;
      draw();
    }
    return;
  }

  if (ev.button !== 0) return;
  const c = chunkAtScreen(p.x, p.y);
  const exists = !!chunkAt(c.x, c.z);
  dragMode = 'select';
  dragStart = { x: p.x, y: p.y, cx: c.x, cz: c.z };
  dragAnchor = exists ? { x: c.x, z: c.z } : null;
  moved = false;
  if (!exists) {
    // 空白处按下：准备平移（如果没拖动则视为取消选择）
    selection.clear();
  }
  window.addEventListener('mousemove', onWindowMove);
  window.addEventListener('mouseup', onWindowUp);
}

function onMove(ev: MouseEvent) {
  if (loading.value) return;
  const p = localPos(ev);
  const c = chunkAtScreen(p.x, p.y);
  const prev = hoverChunk.value;
  hoverChunk.value = chunkAt(c.x, c.z) || null;
  if (!prev || !hoverChunk.value || prev.x !== hoverChunk.value.x || prev.z !== hoverChunk.value.z) draw();
}

function onLeave() { hoverChunk.value = null; draw(); }

function onWindowMove(ev: MouseEvent) {
  if (dragMode === 'none') return;
  const w = wrap.value; if (!w) return;
  const r = w.getBoundingClientRect();
  const px = ev.clientX - r.left, py = ev.clientY - r.top;

  if (dragMode === 'pan') {
    panX = px - panStart.x; panY = py - panStart.y;
    draw();
    return;
  }

  if (dragMode === 'select') {
    if (Math.abs(px - dragStart.x) > 3 || Math.abs(py - dragStart.y) > 3) moved = true;
    if (!dragAnchor) {
      // 空白处拖动 = 平移
      if (moved) { panX += px - dragStart.x; panY += py - dragStart.y; dragStart.x = px; dragStart.y = py; draw(); }
      return;
    }
    const c2 = chunkAtScreen(px, py);
    selection.clear();
    const x0 = Math.min(dragAnchor.x, c2.x), x1 = Math.max(dragAnchor.x, c2.x);
    const z0 = Math.min(dragAnchor.z, c2.z), z1 = Math.max(dragAnchor.z, c2.z);
    for (const ch of chunks.value) {
      if (ch.x >= x0 && ch.x <= x1 && ch.z >= z0 && ch.z <= z1) selection.add(key(ch.x, ch.z));
    }
    draw();
  }
}

function onUp() {
  if (dragMode === 'select' && dragAnchor) {
    if (!moved) { selection.clear(); selection.add(key(dragAnchor.x, dragAnchor.z)); }
  }
  dragMode = 'none';
  dragAnchor = null;
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
  draw();
}

function onWindowUp() {
  dragMode = 'none';
  dragAnchor = null;
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
  draw();
}

// 全局点击关闭菜单
function onDocClick() { if (menu.open) menu.open = false; }

// ---------------- 数据加载与操作 ----------------

async function loadInstances() {
  try { const res = await invoke<any>('instances.list'); instances.value = res.instances || []; } catch { /* ignore */ }
}

async function onInstanceChange() {
  worlds.value = []; worldName.value = ''; chunks.value = []; chunkMap.clear(); selection.clear();
  if (!instanceName.value) { draw(); return; }
  try {
    const res = await invoke<any>('instances.detail', { name: instanceName.value });
    worlds.value = res.worlds || [];
    if (worlds.value.length) { worldName.value = worlds.value[0].folder; await load(); }
    else draw();
  } catch (e: any) { toast(e.message, 'error'); }
}

async function importWorld() {
  if (loading.value || busy.value) return;
  try {
    const res = await invoke<any>('chunk.import');
    if (!res?.ok) { if (!res?.cancelled) toast(res.error || '导入失败', 'error', 5000); return; }
    importedWorlds.value = res.worlds || [];
    worldName.value = res.folder;
    dim.value = 0;
    toast('已导入存档：' + res.name, 'ok');
    await load();
  } catch (e: any) { toast(e.message, 'error', 5000); }
}

async function load() {
  if (!worldName.value) return;
  loading.value = true; loadError.value = ''; selection.clear(); chunks.value = []; chunkMap.clear();
  try {
    const res = await invoke<any>('chunk.load', { instance: instanceName.value, world: worldName.value, dim: dim.value });
    if (!res.ok) { loadError.value = res.error || '读取失败'; chunks.value = []; chunkMap.clear(); }
    else { setChunks(res.chunks); canUndo.value = !!res.canUndo; undoDepth.value = res.undoDepth || 0; }
    await nextTick(); fitView();
  } catch (e: any) { loadError.value = e.message; }
  finally { loading.value = false; }
}

function selectedChunks() {
  return [...selection].map((k) => k.split(',').map(Number));
}

async function op(kind: string) {
  if (busy.value) return;
  // 右键菜单触发的操作：click 冒泡到 document 之前这里还看得到 menu.open=true，先把右键点记下来再关菜单。
  const fromMenu = menu.open;
  const ctxX = menu.chunkX, ctxZ = menu.chunkZ;
  menu.open = false;
  const list = selectedChunks();
  if ((kind === 'regen' || kind === 'air' || kind === 'copy' || kind === 'cut') && !list.length) { toast('先用左键选中区块', 'info'); return; }
  if (kind === 'paste' && !clipboard.value) { toast('剪贴板是空的，先复制或剪切区块', 'info'); return; }

  let targetX = 0, targetZ = 0;
  if (kind === 'paste') {
    if (fromMenu) {
      // 右键「粘贴到此处」：锚点就是右键点的那个区块
      targetX = ctxX; targetZ = ctxZ;
    } else if (list.length) {
      // 侧栏按钮「粘贴到选区中心」：用当前选区中心，绝不能用上一次右键菜单残留的坐标
      let minX = Infinity, maxX = -Infinity, minZ = Infinity, maxZ = -Infinity;
      for (const c of list) { if (c[0] < minX) minX = c[0]; if (c[0] > maxX) maxX = c[0]; if (c[1] < minZ) minZ = c[1]; if (c[1] > maxZ) maxZ = c[1]; }
      targetX = Math.round((minX + maxX) / 2);
      targetZ = Math.round((minZ + maxZ) / 2);
    } else {
      toast('先在要粘贴的位置右键，或先用左键选中目标区块', 'info');
      return;
    }
  }

  busy.value = true; busyText.value = labelOf(kind);
  try {
    const payload: any = {
      instance: instanceName.value, world: worldName.value, dim: dim.value, op: kind,
      chunks: list, yMin: Number(yMin.value) || -64, yMax: Number(yMax.value) || 319,
    };
    if (kind === 'paste') {
      payload.targetX = targetX; payload.targetZ = targetZ;
      payload.transform = pasteTransform.value;   // 旋转 / 镜像后粘贴（原样 = 'none'）
    }
    const res = await invoke<any>('chunk.op', payload);
    if (!res.ok) { toast(res.error || (labelOf(kind) + '失败'), 'error', 5000); lastMessage.value = '✗ ' + (res.error || '失败'); return; }
    if (res.message) { toast(res.message, 'ok', 4000); lastMessage.value = res.message; }
    if (res.chunks) {
      setChunks(res.chunks);
      canUndo.value = true;
      if (kind === 'cut' || kind === 'regen' || kind === 'air') selection.clear();
    }
    if (res.clipboard !== undefined) clipboard.value = res.clipboard;
    if (kind === 'copy' || kind === 'cut') {
      try { clipboard.value = await invoke('chunk.clipboard'); } catch { /* ignore */ }
    }
    draw();
  } catch (e: any) { toast(e.message, 'error', 5000); lastMessage.value = '✗ ' + e.message; }
  finally { busy.value = false; busyText.value = ''; }
}

function labelOf(kind: string) {
  return kind === 'regen' ? '正在重新生成…' : kind === 'air' ? '正在替换为空气…' : kind === 'copy' ? '正在复制…'
    : kind === 'cut' ? '正在剪切…' : kind === 'paste' ? '正在粘贴…' : '处理中…';
}

// ---------------- 选区工具 / 筛选 / 字段修改 ----------------

function selectAll() { for (const c of chunks.value) selection.add(key(c.x, c.z)); draw(); }
function invertSelection() { for (const c of chunks.value) { const k = key(c.x, c.z); if (selection.has(k)) selection.delete(k); else selection.add(k); } draw(); }
function clearSelection() { selection.clear(); draw(); }

async function analyzeArea() {
  const keys = [...selection];
  if (!keys.length || areaBusy.value) return;
  areaBusy.value = true; areaResult.value = null;
  try {
    const list = keys.map((k) => k.split(',').map(Number));
    const res = await invoke<any>('chunk.areaAnalyze', { instance: instanceName.value, world: worldName.value, dim: dim.value, chunks: list }, 600000);
    if (!res?.ok) { toast(res?.error || '分析失败', 'error', 5000); return; }
    areaResult.value = res;
    areaResult.value.containers = res.containers || [];
    // 容器 id 去掉命名空间已在后端处理；这里只提示概要
    toast(`已分析 ${res.scanned} 个区块：矿石方块 ${res.oresTotal} 个，容器 ${res.containerCount} 个`, 'ok', 4000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
  finally { areaBusy.value = false; }
}

async function exportSelection() {
  if (!selection.size) return;
  try {
    const res = await invoke<any>('chunk.selectionExport', { chunks: selectedChunks() });
    if (res?.ok) toast(`已导出 ${res.count} 个区块坐标：${res.path}`, 'ok', 5000);
    else if (!res?.cancelled) toast(res?.error || '导出失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
}
async function importSelection() {
  try {
    const res = await invoke<any>('chunk.selectionImport');
    if (!res?.ok) { if (!res?.cancelled) toast(res?.error || '导入失败', 'error', 5000); return; }
    selection.clear();
    let missing = 0;
    for (const pair of res.chunks || []) {
      const k = key(pair[0], pair[1]);
      if (chunkMap.has(k)) selection.add(k); else missing++;
    }
    draw();
    toast(`已从 CSV 载入 ${res.count} 个坐标：当前存档里存在 ${res.count - missing} 个` + (missing ? `，不在当前视野 / 存档里的 ${missing} 个已忽略` : ''), 'ok', 5000);
  } catch (e: any) { toast(e.message, 'error', 5000); }
}

async function runFilter(): Promise<number[][] | null> {
  if (filtering.value) return null;
  if (!worldName.value) { toast('先加载一个存档', 'info'); return null; }
  const cs = criteria.value.filter((c) => c.value.trim().length > 0 || c.type === 'deleteStructures');
  if (!cs.length) { toast('至少填写一条筛选条件的值', 'info'); return null; }
  filtering.value = true; filterResult.value = '';
  try {
    const payload: any = {
      instance: instanceName.value, world: worldName.value, dim: dim.value,
      match: filterMatch.value, criteria: cs.map((c) => ({ type: c.type, op: critOps(c.type).length > 1 ? c.op : '=', value: c.value.trim() })),
    };
    if (filterScopeSelection.value && selection.size) payload.scope = selectedChunks();
    const res = await invoke<any>('chunk.filter', payload, 300000);
    if (!res?.ok) { toast(res?.error || '筛选失败', 'error', 5000); return null; }
    filterResult.value = `匹配 ${res.count} 个 · 扫描 ${res.scanned} 个 · ${res.elapsedMs} ms` + (res.failed ? ` · 读取失败 ${res.failed} 个` : '');
    return res.chunks || [];
  } catch (e: any) { toast(e.message, 'error', 5000); return null; }
  finally { filtering.value = false; }
}

async function filterSelect(mode: 'replace' | 'add' | 'subtract' | 'delete') {
  const hits = await runFilter();
  if (!hits) return;
  if (mode === 'delete') {
    if (!hits.length) { toast('没有匹配的区块可删除', 'info'); return; }
    if (!window.confirm(`确定删除匹配的 ${hits.length} 个区块吗？\n\n· 区块会从存档里移除，下次进入游戏时按种子重新生成\n· 写前自动备份到存档目录，可以用「撤销」恢复\n· 游戏正在运行时不能删除`)) return;
    if (busy.value) return;
    busy.value = true; busyText.value = '正在删除匹配的区块…';
    try {
      const res = await invoke<any>('chunk.op', {
        instance: instanceName.value, world: worldName.value, dim: dim.value, op: 'regen',
        chunks: hits, yMin: -64, yMax: 319,
      }, 600000);
      if (!res?.ok) { toast(res?.error || '删除失败', 'error', 5000); lastMessage.value = '✗ ' + (res?.error || '删除失败'); return; }
      setChunks(res.chunks);
      selection.clear();
      canUndo.value = !!res.canUndo; undoDepth.value = res.undoDepth || 0;
      toast(res.message || `已删除 ${hits.length} 个区块`, 'ok', 5000);
      lastMessage.value = res.message || '';
      draw();
    } catch (e: any) { toast(e.message, 'error', 5000); }
    finally { busy.value = false; busyText.value = ''; }
    return;
  }
  if (mode === 'replace') selection.clear();
  for (const pair of hits) {
    const k = key(pair[0], pair[1]);
    if (!chunkMap.has(k)) continue;
    if (mode === 'subtract') selection.delete(k); else selection.add(k);
  }
  draw();
  toast(`${mode === 'replace' ? '选中' : mode === 'add' ? '追加' : '移除'}了 ${hits.length} 个匹配的区块`, 'ok');
}

async function applyTransform() {
  if (busy.value) return;
  const list = selectedChunks();
  if (!list.length) { toast('先选中要修改的区块（左键点选 / 框选，或上面的筛选 / 全选）', 'info'); return; }
  const label = tfFields.find((f) => f.key === tfField.value)?.label || tfField.value;
  if (!window.confirm(`对选中的 ${list.length} 个区块应用「${label}」？\n\n写前会自动备份，可以用「撤销」恢复。`)) return;
  busy.value = true; busyText.value = '正在修改字段…';
  try {
    const res = await invoke<any>('chunk.transform', {
      instance: instanceName.value, world: worldName.value, dim: dim.value, chunks: list,
      field: tfField.value, value: tfValue.value, from: tfFrom.value, to: tfTo.value,
      yMin: Number(yMin.value) || -64, yMax: Number(yMax.value) || 319,
    }, 600000);
    if (!res?.ok) {
      toast(res?.error || '修改失败', 'error', 5500); lastMessage.value = '✗ ' + (res?.error || '修改失败');
      return;
    }
    lastMessage.value = res.message || '';
    toast(res.message || '已修改', 'ok', 4500);
    if (res.chunks) setChunks(res.chunks);
    canUndo.value = !!res.canUndo; undoDepth.value = res.undoDepth || 0;
    draw();
  } catch (e: any) { toast(e.message, 'error', 5500); lastMessage.value = '✗ ' + e.message; }
  finally { busy.value = false; busyText.value = ''; }
}

async function undo() {
  // 导入的存档没有所属实例（instanceName 可能为空），只要求有 worldName
  if (!worldName.value || busy.value) return;
  busy.value = true; busyText.value = '正在撤销…';
  try {
    const res = await invoke<any>('chunk.undo', { instance: instanceName.value, world: worldName.value, dim: dim.value });
    if (res.ok) {
      toast(res.message || '已撤销', 'ok');
      lastMessage.value = res.message || '已撤销';
      if (res.chunks) setChunks(res.chunks);
      canUndo.value = false;
      try { const r = await invoke<any>('chunk.load', { instance: instanceName.value, world: worldName.value, dim: dim.value }); if (r.ok) { canUndo.value = !!r.canUndo; undoDepth.value = r.undoDepth || 0; } } catch { /* ignore */ }
      draw();
    } else toast(res.error || res.message || '没有可撤销的操作', 'info');
  } catch (e: any) { toast(e.message, 'error'); }
  finally { busy.value = false; busyText.value = ''; }
}

let resizeObs: ResizeObserver | null = null;

onMounted(async () => {
  document.addEventListener('click', onDocClick);
  await loadInstances();
  try { const imp = await invoke<any>('chunk.imported'); importedWorlds.value = imp?.worlds || []; } catch { /* ignore */ }
  if (instanceName.value) await onInstanceChange();
  else if (importedWorlds.value.length) { worldName.value = importedWorlds.value[0].folder; await load(); }
  try { clipboard.value = await invoke('chunk.clipboard'); } catch { /* ignore */ }
  await nextTick();
  resizeCanvas();
  if (wrap.value) {
    resizeObs = new ResizeObserver(() => { resizeCanvas(); });
    resizeObs.observe(wrap.value);
  }
});
onUnmounted(() => {
  document.removeEventListener('click', onDocClick);
  resizeObs?.disconnect();
  window.removeEventListener('mousemove', onWindowMove);
  window.removeEventListener('mouseup', onWindowUp);
});
</script>

<style scoped>
.head { margin-bottom: 14px; }
.toolbar { display: flex; align-items: flex-end; gap: 10px; padding: 10px 14px; flex-wrap: wrap; }
.ctrl { display: flex; flex-direction: column; gap: 4px; }
.editor { display: flex; gap: 14px; margin-top: 12px; align-items: flex-start; }
.map-card { flex: 1; min-width: 0; padding: 10px; }
.map-toolbar { display: flex; align-items: center; gap: 8px; padding: 2px 4px 8px; flex-wrap: wrap; }
.canvas-wrap { position: relative; height: calc(100vh - 330px); min-height: 340px; border-radius: 10px; overflow: hidden; background: var(--surface-2); }
canvas { display: block; cursor: crosshair; }
.map-overlay { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; gap: 8px; background: color-mix(in srgb, var(--surface-2) 82%, transparent); color: var(--text-2); font-size: 13px; }
.ov-select { height: 28px; font-size: 12px; padding: 0 8px; }
.ov-legend { display: inline-flex; align-items: center; gap: 4px; }
.ov-bar { display: inline-block; width: 46px; height: 8px; border-radius: 4px; background: linear-gradient(90deg, rgb(43,74,160), rgb(40,160,170), rgb(90,180,90), rgb(230,200,60), rgb(210,70,50)); }
.crit-row { display: flex; gap: 5px; align-items: center; margin-bottom: 6px; }
.crit-row .select, .crit-row .input { height: 28px; font-size: 12px; padding: 0 6px; min-width: 0; }
.crit-type { flex: 1.25; }
.crit-op { flex: 0 0 74px; width: 74px; }
.crit-val { flex: 1; min-width: 0; }
.map-overlay.error { color: var(--danger); }
.map-foot { display: flex; align-items: center; gap: 10px; padding: 8px 4px 2px; flex-wrap: wrap; }
.side { width: 290px; flex: none; display: flex; flex-direction: column; gap: 12px; max-height: calc(100vh - 230px); overflow-y: auto; }
.side-card { padding: 14px; }
.help-list { display: flex; flex-direction: column; gap: 6px; margin-top: 8px; line-height: 1.65; }
.help-list b { color: var(--text-2); font-weight: 600; }
.last-msg { border-color: color-mix(in srgb, var(--accent) 30%, var(--border)); }
.ctx-menu { position: fixed; z-index: 2000; min-width: 220px; padding: 6px; box-shadow: var(--shadow-3); border-radius: 12px; }
.ctx-title { padding: 6px 10px 4px; }
.ctx-item { display: flex; align-items: center; gap: 9px; width: 100%; height: 32px; padding: 0 10px; border: none; border-radius: 8px; background: transparent; color: var(--text); font-size: 12.5px; cursor: pointer; text-align: left; transition: background var(--dur-fast) var(--ease); }
.ctx-item:hover { background: var(--surface-3); }
.ctx-item:disabled { opacity: 0.45; cursor: not-allowed; }
.ctx-sep { height: 1px; background: var(--border); margin: 5px 6px; }
@media (max-width: 1100px) { .editor { flex-direction: column; } .side { width: 100%; max-height: none; } }
.ana-chips { display: flex; flex-wrap: wrap; gap: 5px; margin-top: 8px; }
.ana-chips .chip { font-size: 11px; height: 22px; }
.ana-cont { margin-top: 4px; display: flex; flex-direction: column; gap: 3px; max-height: 190px; overflow-y: auto; }
.ana-cont-row { font-size: 11.5px; line-height: 1.6; padding: 4px 6px; border-radius: 7px; background: var(--surface-2); word-break: break-word; }
.mono { font-family: var(--mono); }
</style>
