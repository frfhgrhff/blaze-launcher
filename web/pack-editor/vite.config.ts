import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { fileURLToPath, URL } from 'node:url'

// Blaze Launcher 整合包清单编辑器
// 产物是纯静态文件，可以放进启动器的 Assets/webpackeditor 里做内置页面，
// 也可以单独部署给服务器管理员用。
export default defineConfig({
  plugins: [vue()],
  base: './',
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    // 单文件内联，方便启动器直接读取
    assetsInlineLimit: 1024 * 1024,
    rollupOptions: {
      output: {
        manualChunks: undefined,
      },
    },
  },
  server: {
    port: 5180,
    strictPort: false,
  },
})