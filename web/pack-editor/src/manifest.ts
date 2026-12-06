/**
 * 整合包清单类型 —— 与 C# 端 Blaze Launcher 的整合包读取逻辑保持一致。
 *
 * 启动器读取整合包时会看这几个文件：
 *   · modrinth.index.json    —— Modrinth 格式（files[] 带 downloads / hashes）
 *   · manifest.json          —— CurseForge 格式（minecraft.modLoaders / files[]）
 *   · quartzcraft-pack.json  —— 本启动器自己的扩展清单（补充中文名、分类、依赖）
 *
 * 这个编辑器把三种格式统一成一个友好的界面，导出时按目标格式序列化。
 */

/** 加载器种类。 */
export type LoaderKind = 'vanilla' | 'fabric' | 'forge' | 'neoforge' | 'quilt'

/** 一个待下载的文件（Modrinth 的 files[] 条目）。 */
export interface PackFile {
  /** 相对整合包根目录的路径，例如 mods/sodium.jar */
  path: string
  /** 下载地址（可多个镜像，按顺序尝试）。 */
  downloads: string[]
  /** 大小（字节）。0 表示未知。 */
  fileSize: number
  /** 哈希：算法名 → 摘要。 */
  hashes: Record<string, string>
  /** 是否必选（CurseForge 的 required）。 */
  required?: boolean
  /** 中文展示名（本启动器扩展）。 */
  displayName?: string
}

/** 整合包的依赖声明。 */
export interface PackDependencies {
  minecraft: string
  [loader: string]: string
}

/** 统一的整合包模型。 */
export interface PackManifest {
  /** 清单格式。 */
  format: 'modrinth' | 'curseforge' | 'quartzcraft'
  name: string
  versionId: string
  summary?: string
  dependencies: PackDependencies
  files: PackFile[]
  /** 作者 / 来源，便于溯源。 */
  author?: string
}

/** 校验问题。 */
export interface ValidationIssue {
  level: 'error' | 'warning'
  /** 出问题的文件路径或字段。 */
  target: string
  message: string
}

/**
 * 校验清单。
 *
 * 目标是「导入启动器之前就发现明显问题」，而不是完整模拟下载：
 *   · 路径必须是相对路径、不能跳出整合包根目录（防止 zip slip）；
 *   · 下载地址必须是 https；
 *   · sha1 / sha512 至少有一个（Modrinth 规范要求）；
 *   · 重复路径会导致后装的覆盖先装的。
 */
export function validatePack(pack: PackManifest): ValidationIssue[] {
  const issues: ValidationIssue[] = []
  const seen = new Set<string>()

  if (!pack.name.trim()) {
    issues.push({ level: 'error', target: 'name', message: '整合包名称不能为空' })
  }
  if (!pack.dependencies.minecraft) {
    issues.push({ level: 'error', target: 'dependencies.minecraft', message: '必须声明 Minecraft 版本' })
  }

  for (const file of pack.files) {
    const path = file.path.trim()

    if (!path) {
      issues.push({ level: 'error', target: path || '(空路径)', message: '文件路径不能为空' })
      continue
    }
    if (path.startsWith('/') || /^[a-zA-Z]:/.test(path)) {
      issues.push({ level: 'error', target: path, message: '必须是相对路径，不能是绝对路径' })
    }
    if (path.split('/').includes('..')) {
      issues.push({ level: 'error', target: path, message: '路径不能包含 ..（防止写到整合包外部）' })
    }
    if (seen.has(path)) {
      issues.push({ level: 'warning', target: path, message: '路径重复，后一个会覆盖前一个' })
    }
    seen.add(path)

    if (file.downloads.length === 0) {
      issues.push({ level: 'error', target: path, message: '缺少下载地址' })
    }
    for (const url of file.downloads) {
      if (!url.startsWith('https://')) {
        issues.push({ level: 'warning', target: path, message: `下载地址不是 https：${url}` })
      }
    }

    const hasStrongHash = Boolean(file.hashes.sha1 || file.hashes.sha512)
    if (!hasStrongHash) {
      issues.push({ level: 'warning', target: path, message: '缺少 sha1 / sha512，无法校验完整性' })
    }
    if (file.fileSize <= 0) {
      issues.push({ level: 'warning', target: path, message: '未声明文件大小，下载进度会不准' })
    }
  }

  return issues
}

/** 统计。 */
export function summarize(pack: PackManifest) {
  const byKind: Record<string, number> = {}
  let totalSize = 0

  for (const file of pack.files) {
    // mods/xxx.jar → mods
    const top = file.path.split('/')[0] || '(根目录)'
    byKind[top] = (byKind[top] ?? 0) + 1
    totalSize += Math.max(0, file.fileSize)
  }

  return { count: pack.files.length, totalSize, byKind }
}

/** 字节数转人类可读。 */
export function formatBytes(bytes: number): string {
  if (bytes <= 0) return '未知'
  const units = ['B', 'KB', 'MB', 'GB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  return `${value.toFixed(value >= 100 || unit === 0 ? 0 : 1)} ${units[unit]}`
}

/** 从 URL 猜一个文件名（导出时补全路径用）。 */
export function fileNameFromUrl(url: string): string {
  try {
    const u = new URL(url)
    const last = u.pathname.split('/').filter(Boolean).pop()
    return last ?? 'unknown.jar'
  } catch {
    return 'unknown.jar'
  }
}