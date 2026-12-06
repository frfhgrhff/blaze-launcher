<script setup lang="ts">
/**
 * 整合包清单编辑器主界面。
 *
 * 设计目标：把「看一眼就知道这个整合包能不能装」放在第一位——
 * 顶部是校验结果（错误 / 警告分开计数），中间是文件表格，右侧是统计。
 * 不做花哨动效，重点是长时间编辑几十上百个条目时不累眼。
 */
import { computed, ref } from 'vue'
import {
  formatBytes,
  summarize,
  validatePack,
  type PackManifest,
  type ValidationIssue,
} from './manifest'
import { parseManifest, serialize } from './formats'

const pack = ref<PackManifest>(emptyPack())
const issues = ref<ValidationIssue[]>([])
const imported = ref<string>('')

function emptyPack(): PackManifest {
  return {
    format: 'modrinth',
    name: '新整合包',
    versionId: '1.0.0',
    summary: '',
    dependencies: { minecraft: '1.21.1', 'fabric-loader': '0.16.0' },
    files: [],
  }
}

const stats = computed(() => summarize(pack.value))
const errorCount = computed(() => issues.value.filter((i) => i.level === 'error').length)
const warningCount = computed(() => issues.value.filter((i) => i.level === 'warning').length)

function revalidate() {
  issues.value = validatePack(pack.value)
}

async function onImport(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file) return
  try {
    const text = await file.text()
    pack.value = parseManifest(JSON.parse(text))
    imported.value = `已导入 ${file.name}（识别为 ${pack.value.format}）`
    revalidate()
  } catch (e) {
    imported.value = `导入失败：${e instanceof Error ? e.message : String(e)}`
  } finally {
    input.value = ''
  }
}

function onExport() {
  revalidate()
  const text = serialize(pack.value)
  const blob = new Blob([text], { type: 'application/json' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = pack.value.format === 'quartzcraft' ? 'quartzcraft-pack.json' : 'modrinth.index.json'
  a.click()
  URL.revokeObjectURL(url)
}

function addFile() {
  pack.value.files.push({
    path: 'mods/新模组.jar',
    downloads: [],
    fileSize: 0,
    hashes: {},
  })
  revalidate()
}

function removeFile(index: number) {
  pack.value.files.splice(index, 1)
  revalidate()
}

function newPack() {
  pack.value = emptyPack()
  issues.value = []
  imported.value = ''
}
</script>

<template>
  <div class="app">
    <header class="bar">
      <div class="brand">
        <span class="logo">◆</span>
        <div>
          <h1>整合包清单编辑器</h1>
          <p>Blaze Launcher · 支持 Modrinth / CurseForge / Quartzcraft 三种格式</p>
        </div>
      </div>
      <div class="actions">
        <label class="btn">
          导入清单
          <input type="file" accept=".json" hidden @change="onImport" />
        </label>
        <button class="btn" @click="newPack">新建</button>
        <button class="btn primary" @click="onExport">导出</button>
      </div>
    </header>

    <p v-if="imported" class="notice">{{ imported }}</p>

    <!-- 校验结果 -->
    <section class="checks" :class="{ ok: errorCount === 0 && warningCount === 0 }">
      <span v-if="errorCount === 0 && warningCount === 0" class="pass">✓ 校验通过，可以导入启动器</span>
      <span v-else>
        <span v-if="errorCount" class="err">{{ errorCount }} 个错误</span>
        <span v-if="warningCount" class="warn">{{ warningCount }} 个警告</span>
      </span>
      <button class="btn tiny" @click="revalidate">重新校验</button>
    </section>

    <ul v-if="issues.length" class="issue-list">
      <li v-for="(issue, i) in issues" :key="i" :class="issue.level">
        <strong>{{ issue.target }}</strong>
        <span>{{ issue.message }}</span>
      </li>
    </ul>

    <div class="layout">
      <main class="main">
        <!-- 基本信息 -->
        <section class="card">
          <h2>基本信息</h2>
          <div class="grid2">
            <label>
              名称
              <input v-model="pack.name" @input="revalidate" />
            </label>
            <label>
              版本号
              <input v-model="pack.versionId" @input="revalidate" />
            </label>
            <label>
              导出格式
              <select v-model="pack.format">
                <option value="modrinth">Modrinth</option>
                <option value="quartzcraft">Quartzcraft</option>
              </select>
            </label>
            <label>
              Minecraft 版本
              <input v-model="pack.dependencies.minecraft" @input="revalidate" />
            </label>
          </div>
          <label class="full">
            简介
            <textarea v-model="pack.summary" rows="2" />
          </label>
        </section>

        <!-- 文件表 -->
        <section class="card">
          <div class="card-head">
            <h2>文件（{{ stats.count }}）</h2>
            <button class="btn tiny" @click="addFile">+ 添加</button>
          </div>
          <table>
            <thead>
              <tr>
                <th>路径</th>
                <th>下载地址</th>
                <th class="num">大小</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="(file, i) in pack.files" :key="i">
                <td><input v-model="file.path" @input="revalidate" /></td>
                <td>
                  <input
                    :value="file.downloads.join(' ')"
                    placeholder="https://..."
                    @input="
                      file.downloads = ($event.target as HTMLInputElement).value
                        .split(/\s+/)
                        .filter(Boolean);
                      revalidate()
                    "
                  />
                </td>
                <td class="num">{{ formatBytes(file.fileSize) }}</td>
                <td><button class="btn tiny danger" @click="removeFile(i)">删除</button></td>
              </tr>
              <tr v-if="!pack.files.length">
                <td colspan="4" class="empty">还没有文件。导入一个现有清单，或点「+ 添加」手工填。</td>
              </tr>
            </tbody>
          </table>
        </section>
      </main>

      <!-- 统计 -->
      <aside class="side">
        <section class="card">
          <h2>统计</h2>
          <dl>
            <div><dt>文件数</dt><dd>{{ stats.count }}</dd></div>
            <div><dt>总体积</dt><dd>{{ formatBytes(stats.totalSize) }}</dd></div>
            <div><dt>Minecraft</dt><dd>{{ pack.dependencies.minecraft || '—' }}</dd></div>
          </dl>
        </section>
        <section class="card">
          <h2>按目录</h2>
          <ul class="kinds">
            <li v-for="(count, kind) in stats.byKind" :key="kind">
              <span>{{ kind }}</span><b>{{ count }}</b>
            </li>
            <li v-if="!stats.count" class="empty">—</li>
          </ul>
        </section>
      </aside>
    </div>
  </div>
</template>