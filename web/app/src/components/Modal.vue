<template>
  <Teleport to="body">
    <Transition name="modal" appear>
      <div v-if="open" class="overlay" @mousedown.self="$emit('close')">
        <div class="modal card raised" :style="{ width: width + 'px' }" role="dialog" aria-modal="true">
          <header class="modal-head">
            <div class="modal-title">{{ title }}</div>
            <button class="icon-btn" @click="$emit('close')" aria-label="关闭"><Icon name="x" :size="17" /></button>
          </header>
          <div class="modal-body"><slot /></div>
          <footer v-if="$slots.footer" class="modal-foot"><slot name="footer" /></footer>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>

<script setup lang="ts">
import { onBeforeUnmount, watch } from 'vue';
import Icon from './Icon.vue';

const props = withDefaults(defineProps<{ open: boolean; title?: string; width?: number }>(), {
  title: '',
  width: 460,
});
const emit = defineEmits<{ (e: 'close'): void }>();

function onKey(e: KeyboardEvent) {
  if (e.key === 'Escape' && props.open) emit('close');
}
watch(() => props.open, (v) => {
  window.removeEventListener('keydown', onKey);   // 先移除再加，避免重复绑定
  if (v) window.addEventListener('keydown', onKey);
}, { immediate: true });
onBeforeUnmount(() => window.removeEventListener('keydown', onKey));
</script>

<style scoped>
.overlay {
  position: fixed;
  inset: 0;
  z-index: 1000;
  background: var(--overlay);
  backdrop-filter: blur(3px);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 24px;
}
.modal {
  max-width: calc(100vw - 48px);
  max-height: calc(100vh - 64px);
  display: flex;
  flex-direction: column;
  overflow: hidden;
  box-shadow: var(--shadow-3);
  border-radius: var(--radius-lg);
}
.modal-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 16px 16px 10px 22px;
}
.modal-title { font-size: 15px; font-weight: 600; }
.modal-body { padding: 4px 22px 18px; overflow-y: auto; line-height: 1.65; }
.modal-foot {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  padding: 12px 22px 18px;
  border-top: 1px solid var(--border);
  background: var(--surface-2);
}

/* 弹窗动画：遮罩淡入 + 卡片缩放上浮 */
.modal-enter-active { transition: opacity var(--dur) var(--ease); }
.modal-leave-active { transition: opacity var(--dur-fast) var(--ease); }
.modal-enter-from, .modal-leave-to { opacity: 0; }
.modal-enter-active .modal { animation: dialog-in var(--dur-slow) var(--ease-out); }
.modal-leave-active .modal { transform: scale(0.97); opacity: 0.6; transition: transform var(--dur-fast) var(--ease), opacity var(--dur-fast) var(--ease); }
</style>
