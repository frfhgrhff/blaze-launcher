/**
 * 版本类型 → 旧版自带的等距方块图标（用户指定的语义）：
 *   草方块 = 正式版（ver-vanilla.png）
 *   金块   = 愚人节版（ver-april.png）
 *   命令方块 = 快照（ver-snapshot.png）
 *   原石   = 远古版（ver-old.png）
 * 图标只用于版本 / 实例的「版本类型」标识，不再乱贴在首页功能卡片上。
 */
export interface VersionIconInfo { src: string; label: string }

const BASE = '/legacy-icons/icons/';

// 已发布的愚人节版本（含社区常用写法；未来的新愚人节版本用关键词兜底）
const APRIL_FOOLS_IDS = new Set([
  '2.0', '15w14a', '1.rv-pre1', '3d shareware v1.34', '20w14infinite',
  '22w13oneblockatatime', '23w13a_or_b', '24w14potato', '25w14craftmine',
]);
const APRIL_FOOLS_RE = /(potato|craftmine|infinite|oneblockatatime|a_or_b|shareware|^15w14a$|^1\.rv-pre1$)/i;
const SNAPSHOT_RE = /^\d{2}w\d{2}[a-z]$/i;
const OLD_RE = /^(a\d+\.|b\d+\.|c0\.|inf-|rd-|classic|indev|infdev)/i;

/** 是否像愚人节版本（供徽章文案 / 特殊处理复用）。 */
export function isAprilFools(id?: string, type?: string): boolean {
  const s = String(id || '').trim().toLowerCase();
  if (!s) return false;
  return APRIL_FOOLS_IDS.has(s) || APRIL_FOOLS_RE.test(s);
}

/** 判断版本类型：返回 'april' | 'snapshot' | 'old' | 'release'。 */
export function versionKind(id?: string, type?: string): 'april' | 'snapshot' | 'old' | 'release' {
  const s = String(id || '').trim();
  const t = String(type || '').toLowerCase();
  if (isAprilFools(s, t)) return 'april';
  if (t === 'old_alpha' || t === 'old_beta' || OLD_RE.test(s)) return 'old';
  if (t === 'snapshot' || SNAPSHOT_RE.test(s)) return 'snapshot';
  return 'release';
}

export function versionIcon(id?: string, type?: string): VersionIconInfo {
  switch (versionKind(id, type)) {
    case 'april': return { src: BASE + 'ver-april.png', label: '愚人节版（金块）' };
    case 'snapshot': return { src: BASE + 'ver-snapshot.png', label: '快照（命令方块）' };
    case 'old': return { src: BASE + 'ver-old.png', label: '远古版（原石）' };
    default: return { src: BASE + 'ver-vanilla.png', label: '正式版（草方块）' };
  }
}
