<template>
  <div class="page skin">
    <div class="head">
      <div>
        <div class="page-title">皮肤</div>
        <div class="page-sub">内置与本地导入的皮肤；选择后写入离线皮肤配置（正版账号的皮肤由微软 / Mojang 决定）</div>
      </div>
      <div class="row" style="gap: 8px">
        <button class="btn" @click="importSkin"><Icon name="folder" :size="14" /> 导入皮肤 PNG…</button>
        <button class="btn" @click="reset"><Icon name="refresh" :size="14" /> 恢复默认</button>
      </div>
    </div>

    <div class="skin-grid">
      <div class="card preview-card">
        <div class="preview-box">
          <img v-if="previewUrl" :src="previewUrl" class="preview-img" alt="皮肤贴图" />
          <div v-else class="muted tiny">选择左侧的皮肤查看贴图</div>
        </div>
        <div style="margin-top: 10px">
          <div class="skin-name">{{ previewLabel || '—' }}</div>
          <div class="tiny muted" style="margin-top: 2px">{{ previewOrigin }}</div>
        </div>
        <div class="row" style="gap: 8px; margin-top: 12px">
          <button class="btn primary" :disabled="selected < 0 || selected === activeIndex" @click="useSkin"><Icon name="check" :size="14" /> {{ selected === activeIndex ? '当前正在使用' : '使用这个皮肤' }}</button>
        </div>
        <div class="tiny muted" style="margin-top: 10px; line-height: 1.65">支持 64×64（含第二层）或 64×32 的 PNG。离线皮肤写入游戏目录的 CustomSkinLoader 本地皮肤，正版登录时游戏仍显示正版皮肤。</div>
      </div>

      <div class="entries">
        <div v-for="(e, i) in entries" :key="i" class="card entry" :class="{ on: i === selected, active: i === activeIndex }" @click="select(i)">
          <div class="entry-ico"><Icon name="palette" :size="17" /></div>
          <div class="grow" style="min-width: 0">
            <div class="row" style="gap: 6px"><span class="skin-name ellipsis">{{ e.label }}</span><span v-if="i === activeIndex" class="chip ok">使用中</span></div>
            <div class="tiny muted">{{ e.originText }}</div>
          </div>
        </div>
        <div v-if="!entries.length" class="empty card"><div class="empty-title">没有皮肤条目</div></div>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue';
import Icon from '../components/Icon.vue';
import { invoke } from '../bridge';
import { toast } from '../store';

const entries = ref<any[]>([]);
const activeIndex = ref(-1);
const selected = ref(-1);
const previewUrl = ref('');
const previewLabel = ref('');
const previewOrigin = ref('');

function apply(res: any) {
  entries.value = res?.entries || [];
  activeIndex.value = entries.value.findIndex((e: any) => e.active);
}

async function reload() {
  try {
    const res = await invoke<any>('skin.list');
    apply(res);
    if (activeIndex.value >= 0) await select(activeIndex.value);
    else if (entries.value.length) await select(0);
  } catch (e: any) { toast(e.message, 'error'); }
}
async function select(i: number) {
  selected.value = i;
  try {
    const res = await invoke<any>('skin.preview', { index: i });
    if (res?.ok) { previewUrl.value = res.dataUrl || ''; previewLabel.value = res.label || ''; previewOrigin.value = res.originText || ''; }
  } catch { /* ignore */ }
}
async function useSkin() {
  if (selected.value < 0) return;
  try {
    const res = await invoke<any>('skin.set', { index: selected.value });
    if (!res?.ok) { toast(res?.error || '设置失败', 'error'); return; }
    apply(res); toast('已切换皮肤：' + (entries.value[selected.value]?.name || ''), 'ok');
  } catch (e: any) { toast(e.message, 'error'); }
}
async function reset() {
  try { const res = await invoke<any>('skin.reset'); apply(res); await reload(); toast('已恢复默认皮肤', 'ok'); }
  catch (e: any) { toast(e.message, 'error'); }
}
async function importSkin() {
  try {
    const res = await invoke<any>('skin.import');
    if (res?.ok) { apply(res); await reload(); toast('已导入皮肤', 'ok'); }
    else if (!res?.cancelled) toast(res?.error || '导入失败', 'error', 5000);
  } catch (e: any) { toast(e.message, 'error'); }
}

onMounted(reload);
</script>

<style scoped>
.head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 14px; flex-wrap: wrap; }
.skin-grid { display: flex; gap: 14px; align-items: flex-start; }
.preview-card { width: 300px; flex: none; padding: 16px; }
.preview-box { height: 250px; border-radius: 10px; border: 1px solid var(--border); display: flex; align-items: center; justify-content: center; overflow: hidden; /* 棋盘格底：皮肤透明像素不再显示成黑底 */ background: repeating-conic-gradient(var(--surface-2) 0% 25%, var(--surface-3) 0% 50%) 50% / 16px 16px; }
.preview-img { width: 240px; height: 240px; object-fit: contain; image-rendering: pixelated; }
.skin-name { font-size: 13.5px; font-weight: 600; }
.entries { flex: 1; min-width: 0; display: grid; grid-template-columns: repeat(auto-fill, minmax(240px, 1fr)); gap: 10px; }
.entry { display: flex; align-items: center; gap: 10px; padding: 12px 14px; cursor: pointer; transition: border-color var(--dur) var(--ease), box-shadow var(--dur) var(--ease); }
.entry:hover { box-shadow: var(--shadow-2); }
.entry.on { border-color: var(--accent); box-shadow: 0 0 0 2px var(--accent-soft); }
.entry-ico { width: 34px; height: 34px; border-radius: 10px; background: var(--surface-3); color: var(--text-2); display: flex; align-items: center; justify-content: center; flex: none; }
@media (max-width: 1000px) { .skin-grid { flex-direction: column; } .preview-card { width: 100%; } .entries { width: 100%; } }
</style>
