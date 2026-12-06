/**
 * 三种整合包清单格式的互转。
 *
 * Modrinth（modrinth.index.json）：
 *   { formatVersion: 1, game: "minecraft", versionId, name, summary,
 *     files: [{ path, hashes, env?, downloads, fileSize }],
 *     dependencies: { minecraft, "fabric-loader" | "forge" | "neoforge" | "quilt-loader" } }
 *
 * CurseForge（manifest.json）：
 *   { minecraft: { version, modLoaders: [{ id: "fabric-0.19.3", primary: true }] },
 *     manifestType: "minecraftModpack", manifestVersion: 1,
 *     name, version, author, files: [{ projectID, fileID, required }] }
 *   ※ CurseForge 用 projectID/fileID 指向自家 CDN，**不含直链**。
 *     所以从 CurseForge 导入时无法还原 downloads，只能保留标识并提示用户。
 *
 * Quartzcraft（quartzcraft-pack.json）：本启动器扩展，直接存直链 + 中文名。
 */

import type { LoaderKind, PackFile, PackManifest } from './manifest'
import { fileNameFromUrl } from './manifest'

// ---------------------------------------------------------------- 导出

export function toModrinth(pack: PackManifest) {
  return {
    formatVersion: 1,
    game: 'minecraft',
    versionId: pack.versionId || '1.0.0',
    name: pack.name,
    ...(pack.summary ? { summary: pack.summary } : {}),
    files: pack.files.map((f) => ({
      path: f.path,
      hashes: f.hashes,
      downloads: f.downloads,
      fileSize: f.fileSize,
    })),
    dependencies: pack.dependencies,
  }
}

export function toQuartzcraft(pack: PackManifest) {
  return {
    format: 'quartzcraft',
    name: pack.name,
    versionId: pack.versionId || '1.0.0',
    summary: pack.summary ?? '',
    author: pack.author ?? '',
    dependencies: pack.dependencies,
    files: pack.files.map((f) => ({
      path: f.path,
      downloads: f.downloads,
      fileSize: f.fileSize,
      hashes: f.hashes,
      required: f.required !== false,
      displayName: f.displayName ?? '',
    })),
  }
}

// ---------------------------------------------------------------- 导入

/** 从任意 JSON 猜测格式并转成统一模型。 */
export function parseManifest(raw: unknown): PackManifest {
  if (!isObject(raw)) throw new Error('清单不是 JSON 对象')

  // Modrinth：有 formatVersion + files
  if ('formatVersion' in raw && Array.isArray((raw as { files?: unknown }).files)) {
    return parseModrinth(raw as Record<string, unknown>)
  }
  // CurseForge：有 manifestType 或 minecraft.modLoaders
  if ('manifestType' in raw || isObject((raw as { minecraft?: unknown }).minecraft)) {
    return parseCurseForge(raw as Record<string, unknown>)
  }
  // 本启动器扩展
  if ((raw as { format?: string }).format === 'quartzcraft') {
    return parseQuartzcraft(raw as Record<string, unknown>)
  }

  throw new Error('无法识别的清单格式（支持 Modrinth / CurseForge / Quartzcraft）')
}

function parseModrinth(raw: Record<string, unknown>): PackManifest {
  const deps = isObject(raw.dependencies) ? raw.dependencies : {}
  return {
    format: 'modrinth',
    name: str(raw.name) || '未命名整合包',
    versionId: str(raw.versionId) || '1.0.0',
    summary: str(raw.summary),
    dependencies: normalizeDeps(deps, str(deps.minecraft) || ''),
    files: (raw.files as unknown[]).filter(isObject).map((f) => parseFile(f)),
  }
}

function parseQuartzcraft(raw: Record<string, unknown>): PackManifest {
  const deps = isObject(raw.dependencies) ? raw.dependencies : {}
  const files = Array.isArray(raw.files) ? raw.files : []
  return {
    format: 'quartzcraft',
    name: str(raw.name) || '未命名整合包',
    versionId: str(raw.versionId) || '1.0.0',
    summary: str(raw.summary),
    author: str(raw.author),
    dependencies: normalizeDeps(deps, str(deps.minecraft) || ''),
    files: files.filter(isObject).map((f) => ({
      ...parseFile(f),
      required: f.required !== false,
      displayName: str(f.displayName),
    })),
  }
}

function parseCurseForge(raw: Record<string, unknown>): PackManifest {
  const mc = isObject(raw.minecraft) ? raw.minecraft : {}
  const loaders = Array.isArray(mc.modLoaders) ? mc.modLoaders.filter(isObject) : []
  const primary = loaders.find((l) => l.primary === true) ?? loaders[0]
  const loaderId = primary ? str(primary.id) : ''

  // "fabric-0.19.3" → fabric
  const loaderKind = (loaderId.split('-')[0] || 'vanilla') as LoaderKind
  const loaders2: Record<string, string> = {
    minecraft: str(mc.version) || '1.20.1',
  }
  if (loaderKind !== 'vanilla' && loaderId) {
    loaders2[`${loaderKind}-loader`] = loaderId.slice(loaderKind.length + 1)
  }

  // CurseForge 只有 projectID/fileID，没有直链
  const files = (Array.isArray(raw.files) ? raw.files : []).filter(isObject).map((f) => {
    const pid = str(f.projectID) || '0'
    const fid = str(f.fileID) || '0'
    const file: PackFile = {
      // 用一个占位路径，用户需要自己补真实 jar 名 / 直链
      path: `mods/curseforge-${pid}-${fid}.jar`,
      downloads: [],
      fileSize: 0,
      hashes: {},
      required: f.required !== false,
      displayName: `CurseForge 项目 ${pid} / 文件 ${fid}`,
    }
    return file
  })

  return {
    format: 'curseforge',
    name: str(raw.name) || '未命名整合包',
    versionId: str(raw.version) || '1.0.0',
    author: str(raw.author),
    dependencies: loaders2,
    files,
  }
}

function parseFile(f: Record<string, unknown>): PackFile {
  const downloads = Array.isArray(f.downloads)
    ? f.downloads.filter((d): d is string => typeof d === 'string')
    : []
  const hashes = isObject(f.hashes)
    ? Object.fromEntries(
        Object.entries(f.hashes).filter((e): e is [string, string] => typeof e[1] === 'string'),
      )
    : {}

  let path = str(f.path)
  // 没写路径就用下载地址推一个
  if (!path && downloads.length > 0) path = `mods/${fileNameFromUrl(downloads[0])}`

  return {
    path,
    downloads,
    fileSize: typeof f.fileSize === 'number' ? f.fileSize : 0,
    hashes,
  }
}

function normalizeDeps(deps: Record<string, unknown>, minecraft: string) {
  const out: Record<string, string> = { minecraft }
  for (const [k, v] of Object.entries(deps)) {
    if (k === 'minecraft') continue
    if (typeof v === 'string') out[k] = v
  }
  return out
}

function str(v: unknown): string {
  return typeof v === 'string' ? v : ''
}

function isObject(v: unknown): v is Record<string, unknown> {
  return typeof v === 'object' && v !== null && !Array.isArray(v)
}

/** 把统一模型序列化成下载用的 .json 字符串。 */
export function serialize(pack: PackManifest): string {
  const obj = pack.format === 'quartzcraft' ? toQuartzcraft(pack) : toModrinth(pack)
  return JSON.stringify(obj, null, 2)
}