<template>
  <span class="struct" :class="{ bitmap: !!src }" :style="{ '--c': color, width: size + 'px', height: size + 'px' }" :title="label">
    <img v-if="src" :src="src" :alt="label || ''" draggable="false" />
    <svg v-else viewBox="0 0 32 32" fill="none" stroke="currentColor" stroke-width="2.1"
         stroke-linecap="round" stroke-linejoin="round" v-html="glyph" />
  </span>
</template>

<script setup lang="ts">
import { computed } from 'vue';

/**
 * 每个结构一种图标（参考 Axolotl 启动器的种子地图做法：不是彩色圆点，而是能一眼认出的图形）。
 * 颜色沿用 SeedMapNative.StructureColor 的语义色，形状是统一的 32 网格描边图形。
 */
const GLYPHS: Record<number, { g: string; c: string }> = {
  1: { c: '#e6b060', g: '<path d="M3 25h26L16 6z"/><path d="M16 25V14"/><path d="M11 25l5-11 5 11"/>' },
  2: { c: '#5ca858', g: '<path d="M4 25h24M7 25v-5h18v5M10 20v-5h12v5M13 15v-5h6v5"/><path d="M14 25v-5h4v5"/>' },
  3: { c: '#6e8460', g: '<path d="M8 14 16 8l8 6"/><path d="M10 14v6h12v-6"/><path d="M10 20v5M22 20v5M10 23h12"/>' },
  4: { c: '#8fa3b8', g: '<path d="M4 25a12 12 0 0 1 24 0z"/><path d="M12 25v-4a4 4 0 0 1 8 0v4"/>' },
  5: { c: '#e0a33a', g: '<path d="M5 15 16 7l11 8"/><path d="M7.5 13.5V25h17V13.5"/><path d="M13 25v-6h6v6"/>' },
  6: { c: '#6e96a0', g: '<path d="M8 25V11h5v14M19 25V15h5v10"/><path d="M8 15h5M19 19h5M4 25h24"/>' },
  7: { c: '#96785a', g: '<path d="M4 20c4 3 16 3 24-1l-4-5H9z"/><path d="M16 14V5M16 6l8 5h-8"/>' },
  8: { c: '#3fa6ad', g: '<path d="M6 25V13l10-6 10 6v12z"/><path d="M12 25V17h8v8M6 19h20M16 7v6"/>' },
  9: { c: '#b07a42', g: '<path d="M3 25V11h26v14z"/><path d="M3 11 16 4l13 7M11 25v-6h4v6M17 25v-6h4v6M8 15h2M22 15h2"/>' },
  10: { c: '#c85a52', g: '<path d="M12 25V9h8v16"/><path d="M10 9h12M12 13h8M10 25h12M16 9V3M16 4h6l-2 2 2 2h-6"/>' },
  11: { c: '#8a6cc0', g: '<path d="M9 25V8a3 3 0 0 1 3-3h8a3 3 0 0 1 3 3v17"/><path d="M9 25h14M13 12h6v7h-6z"/>' },
  12: { c: '#8a6cc0', g: '<path d="M9 25V8a3 3 0 0 1 3-3h8a3 3 0 0 1 3 3v17"/><path d="M9 25h14M13 12h6v7h-6z"/>' },
  13: { c: '#6f62a8', g: '<path d="M6 25V12h5v13M21 25V12h5v13M11 12l5-6 5 6"/><circle cx="16" cy="9" r="2"/><path d="M13 25v-6h6v6"/>' },
  14: { c: '#c9a23a', g: '<rect x="5" y="12" width="22" height="13" rx="2"/><path d="M5 17h22M16 17v4"/><path d="M5 12c0-3 4-5 11-5s11 2 11 5"/>' },
  15: { c: '#8a7c64', g: '<path d="M5 25V9h6v16M21 25V9h6v16M5 9h22"/><path d="m12 25 4-8 4 8"/>' },
  16: { c: '#b8a878', g: '<path d="M8 25V14h16v11"/><path d="M6 14 16 7l10 7M11 25v-6h10v6"/>' },
  17: { c: '#9a7ac8', g: '<path d="M16 4 24 12v10l-8 6-8-6V12z"/><path d="m16 10 5 4v6l-5 3-5-3v-6z"/>' },
  18: { c: '#c05a4c', g: '<path d="M5 25V10h6v15M21 25V10h6v15M11 14h10M11 19h10"/><path d="M5 10V6h3v2h2V6h2v4M20 10V6h3v2h2V6h2v4"/>' },
  19: { c: '#8a5aa8', g: '<path d="M4 25V12h24v13z"/><path d="M4 16h24M9 25v-5h6v5M19 25v-5h6v5M8 12V7h5v5M19 12V7h5v5"/>' },
  20: { c: '#b8a44a', g: '<path d="M16 4l4 6v14h-8V10z"/><path d="M12 14h8M12 20h8M10 25h12M16 4V1"/>' },
  21: { c: '#b088e0', g: '<circle cx="16" cy="16" r="10"/><circle cx="16" cy="16" r="4"/>' },
  22: { c: '#9a86d8', g: '<path d="M4 20c4-6 20-6 24 0-4 5-20 5-24 0z"/><path d="M16 20v-6M12 14h8"/>' },
  23: { c: '#b89070', g: '<path d="M6 25V11a5 5 0 0 1 10 0v3"/><path d="M16 25V15h8v10M6 25h20M21 15v-3"/>' },
  24: { c: '#a67cc8', g: '<rect x="5" y="6" width="22" height="19" rx="2"/><path d="M11 25v-8h10v8M13 17h6M9 11h2M21 11h2M16 6V3"/>' },
  26: { c: '#4a9fe0', g: '<circle cx="16" cy="16" r="11"/><path d="m16 9 7 12H9z"/><circle cx="16" cy="17" r="2.5"/>' },
};

const props = withDefaults(defineProps<{ type: number; size?: number; label?: string; src?: string }>(), {
  size: 26,
  label: '',
  src: '',
});

const glyph = computed(() => (GLYPHS[props.type] || { g: '<circle cx="16" cy="16" r="8"/>' }).g);
const color = computed(() => (GLYPHS[props.type] || { c: '#8a98a8' }).c);
</script>

<style scoped>
.struct {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex: none;
  border-radius: 30%;
  background: color-mix(in srgb, var(--c) 16%, transparent);
  color: color-mix(in srgb, var(--c) 78%, #000);
  box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--c) 26%, transparent);
  transition: transform var(--dur-fast) var(--ease);
}
[data-theme="dark"] .struct {
  color: color-mix(in srgb, var(--c) 82%, #fff);
  background: color-mix(in srgb, var(--c) 22%, transparent);
}
.struct svg { width: 72%; height: 72%; }
.struct.bitmap { background: transparent; box-shadow: none; border-radius: 22%; }
.struct.bitmap img { width: 100%; height: 100%; object-fit: contain; image-rendering: pixelated; border-radius: 22%; filter: drop-shadow(0 1px 1.5px rgba(0, 0, 0, .28)); }
</style>
