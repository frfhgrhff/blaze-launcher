import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';

// 构建产物直接输出到 C# 项目的 WebUI 目录，随 exe 一起发布。
// WebView2 通过虚拟主机 https://breeze.local/ 映射到这个目录。
export default defineConfig({
  plugins: [vue()],
  base: './',
  build: {
    outDir: '../../src/Quartzcraft/WebUI',
    emptyOutDir: true,
    target: 'chrome110',
    cssCodeSplit: false,
    sourcemap: false,
    rollupOptions: {
      output: {
        entryFileNames: 'assets/[name].js',
        chunkFileNames: 'assets/[name].js',
        assetFileNames: 'assets/[name][extname]',
      },
    },
  },
});
