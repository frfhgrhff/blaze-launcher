using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Quartzcraft.Services.Projection;

namespace Quartzcraft.Views.Controls;

/// <summary>
/// 投影（.litematic / .schem / 结构文件）的 3D 预览。
///
/// 没有引 3D 引擎：建筑就是一堆方块，而且绝大多数是轴对齐的，
/// 用「把方块拆成 1/16 单位的小盒子 → 只留可见面 → 正交投影 → 画家算法 → 逐像素采样方块纹理」就够了，
/// 启动器体积一个字节都不用涨。
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "缓存位图在 OnDetachedFromVisualTree 里释放，控件生命周期由 Avalonia 视觉树管理。")]
public sealed class ProjectionView3D : Control
{
    /// <summary>方块几何用 1/16 为单位（和原版模型一致）。</summary>
    private const int Unit = 16;

    private struct PFace
    {
        public ushort X, Y, Z;      // 方块坐标
        public ushort Pal;          // 调色板索引（0 = 空气，不会出现在这里）
        public byte Dir;            // 0..5 = 盒子的六个面，6/7 = 交叉植物面
        public byte P;              // 这个面所在的平面（1/16 单位）
        public byte U0, V0, U1, V1; // 面内矩形（1/16 单位）
        public byte Cut;            // 0 = 正常面；1 = 被上层挡住的顶面；2 = 被下层挡住的底面（分层时补出来）
        public uint Ao;             // 四角的环境光遮蔽，各 1 字节
    }

    private struct Rect16
    {
        public int U0, V0, U1, V1;
        public Rect16(int u0, int v0, int u1, int v1) { U0 = u0; V0 = v0; U1 = u1; V1 = v1; }
        public bool Empty => U1 <= U0 || V1 <= V0;
    }

    private Projection? _proj;
    private BlockTextures? _textures;
    private PFace[] _faces = Array.Empty<PFace>();
    private bool[] _opaque = Array.Empty<bool>();
    private int[] _fluidGroup = Array.Empty<int>();
    private uint[] _fallback = Array.Empty<uint>();

    private int[] _sortIndex = Array.Empty<int>();
    private double[] _depth = Array.Empty<double>();
    private float[] _sx = Array.Empty<float>();
    private float[] _sy = Array.Empty<float>();

    private WriteableBitmap? _bmp;
    private PixelSize _bmpSize;
    private byte[] _buf = Array.Empty<byte>();

    private double _yaw = 0.72;
    private double _pitch = 0.52;
    private double _zoom = 1.0;
    private bool _dragging;
    private Point _last;

    private double _cx, _cy, _cz, _radius = 8;

    // ---- 自动取景（包围盒 + FOV + 宽高比，留 8% 边距）
    private CameraFitResult _fit;
    private bool _hasFit;
    private int _fitW = -1, _fitH = -1;
    private double _bboxMinX, _bboxMinY, _bboxMinZ, _bboxMaxX, _bboxMaxY, _bboxMaxZ;
    private bool _bboxValid;

    // ---- 分层查看
    private int _layerFirst;                    // 内容最低层
    private int _layerLast = -1;                // 内容最高层
    private bool _sliced;                       // 只看 [LayerFrom, LayerTo]
    private int _layerFrom;
    private int _layerTo;

    // 每一层（Y）的真实内容范围：分层时不用重新扫全模型，也不会把空层算进包围盒
    private int[] _lyMinX = Array.Empty<int>();
    private int[] _lyMaxX = Array.Empty<int>();
    private int[] _lyMinZ = Array.Empty<int>();
    private int[] _lyMaxZ = Array.Empty<int>();
    private int[] _lyCount = Array.Empty<int>();

    // 可见几何统计（HUD / 自检用，按需计算并缓存）
    private int _auditKeyFrom = -1, _auditKeyTo = -1;
    private bool _auditKeySliced;
    private int _auditCols, _auditBlocks, _auditFaces;

    /// <summary>分层范围变化（页面刷新文字用）。</summary>
    public event Action? LayerChanged;

    // ---- 自由视角
    private bool _freeMode;
    private double _fx, _fy, _fz;          // 相机世界坐标
    private double _flySpeed = 10;         // 格 / 秒
    private readonly HashSet<Key> _keys = new();
    private DispatcherTimer? _flyTimer;

    // ---- 点选 / 编辑
    private readonly HashSet<int> _selected = new();
    private int? _anchor;                                   // 最后点中的那个
    private readonly List<(int[] Idx, ushort[] Old)> _undo = new();
    private Point _pressPos;
    private bool _pressed;

    /// <summary>选中集合变化（用于刷新页面上的按钮与文字）。</summary>
    public event Action? SelectionChanged;
    /// <summary>方块被编辑（替换 / 删除），页面需要刷新材料列表。</summary>
    public event Action? ModelEdited;

    /// <summary>当前是否为自由视角。</summary>
    public bool IsFreeMode => _freeMode;
    /// <summary>选中的方块数。</summary>
    public int SelectedCount => _selected.Count;
    /// <summary>选中方块的种类名（按最后点中的那个算）。</summary>
    public string? SelectedTypeName
    {
        get
        {
            if (_proj is null) return null;
            if (_anchor is { } a)
            {
                var x = a % _proj.SizeX;
                var z = a / _proj.SizeX % _proj.SizeZ;
                var y = a / (_proj.SizeX * _proj.SizeZ);
                return _proj.BlockName(x, y, z);
            }
            return null;
        }
    }
    public bool CanUndo => _undo.Count > 0;

    private readonly List<BlockBox> _boxes = new(8);
    private readonly List<Rect16> _rest = new(8);

    /// <summary>可见面数。</summary>
    public int FaceCount => _faces.Length;
    /// <summary>模型太大、做了抽样时才为 true。</summary>
    public bool Simplified { get; private set; }
    /// <summary>没找到贴图、用近似色顶上的方块种类数。</summary>
    public int MissingKinds => _textures?.MissingCount ?? 0;
    /// <summary>自动取景算出来的相机距离（格），页面可以显示出来。</summary>
    public double FitDistance => _hasFit ? _fit.Distance : 0;
    /// <summary>内容实际占视口的比例（1 = 刚好塞满）。</summary>
    public double FitCoverage => _hasFit ? Math.Max(_fit.CoverageX, _fit.CoverageY) : 0;

    /// <summary>内容共有多少层（按非空气包围盒算）。</summary>
    public int LayerCount => Math.Max(0, _layerLast - _layerFirst + 1);
    public int LayerFirst => _layerFirst;
    public int LayerLast => _layerLast;
    /// <summary>是否只看某一层（或某一段）。</summary>
    public bool IsSliced => _sliced;
    public int LayerFrom => _layerFrom;
    public int LayerTo => _layerTo;

    /// <summary>当前范围内真正有方块的层数（HUD 的「共 N 层可见」）。</summary>
    public int VisibleLayerCount
    {
        get
        {
            if (_lyCount.Length == 0) return 0;
            var from = _sliced ? Math.Clamp(_layerFrom, _layerFirst, _layerLast) : _layerFirst;
            var to = _sliced ? Math.Clamp(_layerTo, from, _layerLast) : _layerLast;
            var n = 0;
            for (var y = from; y <= to && y < _lyCount.Length; y++)
                if (_lyCount[y] > 0) n++;
            return n;
        }
    }

    /// <summary>当前实际画出来的列数（按真实存在方块的面统计，空列恒为 0）。</summary>
    public int VisibleColumnCount { get { EnsureAudit(); return _auditCols; } }
    /// <summary>当前实际画出来的方块数。</summary>
    public int VisibleBlockCount { get { EnsureAudit(); return _auditBlocks; } }
    /// <summary>当前实际画出来的面数。</summary>
    public int VisibleFaceCount { get { EnsureAudit(); return _auditFaces; } }

    public ProjectionView3D()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    public void SetProjection(Projection? projection, BlockTextures? textures)
    {
        _proj = projection;
        _textures = textures;
        _selected.Clear();
        _anchor = null;
        _undo.Clear();
        _freeMode = false;
        _keys.Clear();
        _sliced = false;
        BuildFaces();
        ResetView();
        SelectionChanged?.Invoke();
        LayerChanged?.Invoke();
        InvalidateVisual();
    }

    public void ResetView()
    {
        _yaw = 0.72;
        _pitch = 0.52;
        FitView();
    }

    /// <summary>
    /// 一键适应视图：保留当前旋转角度，只把滚轮缩放归位并按包围盒重算相机距离。
    /// 分层范围变了也走这里，保证单层 / 一段高度都能正好塞满视口。
    /// </summary>
    public void FitView()
    {
        _zoom = 1.0;
        AutoFit();
        InvalidateVisual();
    }

    /// <summary>
    /// 自动取景：按当前包围盒（分层时只算这一层）+ 相机角度 + 视口宽高比重算距离与居中偏移，
    /// 让内容四边各留 8% 边距、正好塞满视口。载入、切层、窗口缩放、点「适应视图」都会走到这里。
    /// </summary>
    public void AutoFit() => AutoFit(Bounds.Width, Bounds.Height);

    private void AutoFit(double w, double h)
    {
        _hasFit = false;
        var proj = _proj;
        if (proj is null) return;
        if (_lyCount.Length != proj.SizeY) BuildLayerBounds(proj);
        if (_layerLast < _layerFirst) return;

        if (_sliced)
        {
            _layerFrom = Math.Clamp(_layerFrom, _layerFirst, _layerLast);
            _layerTo = Math.Clamp(_layerTo, _layerFrom, _layerLast);
        }

        var from = _sliced ? _layerFrom : _layerFirst;
        var to = _sliced ? _layerTo : _layerLast;

        // 只统计当前分层范围内真正有方块的层：空层不参与取景，单层也能占到 84%
        if (!AggregateBounds(proj, from, to,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ))
        {
            // 这一层恰好是空的：退回全部内容，视图不会塌成一个点
            if (!AggregateBounds(proj, _layerFirst, _layerLast,
                    out minX, out minY, out minZ, out maxX, out maxY, out maxZ))
                return;
        }

        _bboxMinX = minX;
        _bboxMinY = minY;
        _bboxMinZ = minZ;
        _bboxMaxX = maxX;
        _bboxMaxY = maxY;
        _bboxMaxZ = maxZ;
        _bboxValid = true;

        // 还没进布局（Bounds 还是 0）时先只记包围盒，等真正出图时按视口现算
        if (w < 8 || h < 8) return;

        _fit = CameraFit.Compute(minX, minY, minZ, maxX + 1, maxY + 1, maxZ + 1,
            _yaw, _pitch, CameraFit.DefaultFov, w, h);
        _fitW = (int)w;
        _fitH = (int)h;
        _hasFit = true;
    }

    /// <summary>统计 [from, to] 内有方块的层的外接盒；整段都是空气返回 false。</summary>
    private bool AggregateBounds(Projection proj, int from, int to,
        out int minX, out int minY, out int minZ, out int maxX, out int maxY, out int maxZ)
    {
        minX = proj.SizeX; minY = proj.SizeY; minZ = proj.SizeZ;
        maxX = -1; maxY = -1; maxZ = -1;
        from = Math.Max(0, from);
        to = Math.Min(proj.SizeY - 1, to);
        for (var y = from; y <= to; y++)
        {
            if (_lyCount[y] == 0) continue;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (_lyMinX[y] < minX) minX = _lyMinX[y];
            if (_lyMaxX[y] > maxX) maxX = _lyMaxX[y];
            if (_lyMinZ[y] < minZ) minZ = _lyMinZ[y];
            if (_lyMaxZ[y] > maxZ) maxZ = _lyMaxZ[y];
        }
        return maxX >= 0 && maxY >= 0 && maxZ >= 0;
    }

    /// <summary>逐层扫一遍真实方块，记下每层的 XZ 范围、方块数与内容层范围。</summary>
    private void BuildLayerBounds(Projection proj)
    {
        var n = Math.Max(0, proj.SizeY);
        _lyMinX = new int[n];
        _lyMaxX = new int[n];
        _lyMinZ = new int[n];
        _lyMaxZ = new int[n];
        _lyCount = new int[n];
        for (var y = 0; y < n; y++)
        {
            _lyMinX[y] = proj.SizeX;
            _lyMaxX[y] = -1;
            _lyMinZ[y] = proj.SizeZ;
            _lyMaxZ[y] = -1;
        }

        _layerFirst = int.MaxValue;
        _layerLast = -1;
        for (var y = 0; y < n; y++)
        {
            for (var z = 0; z < proj.SizeZ; z++)
            {
                var row = (y * proj.SizeZ + z) * proj.SizeX;
                for (var x = 0; x < proj.SizeX; x++)
                {
                    if (proj.Blocks[row + x] == 0) continue;
                    _lyCount[y]++;
                    if (x < _lyMinX[y]) _lyMinX[y] = x;
                    if (x > _lyMaxX[y]) _lyMaxX[y] = x;
                    if (z < _lyMinZ[y]) _lyMinZ[y] = z;
                    if (z > _lyMaxZ[y]) _lyMaxZ[y] = z;
                }
            }
            if (_lyCount[y] > 0)
            {
                if (y < _layerFirst) _layerFirst = y;
                if (y > _layerLast) _layerLast = y;
            }
        }
        if (_layerLast < 0) _layerFirst = 0;
        if (_layerFrom < _layerFirst || _layerFrom > _layerLast) _layerFrom = _layerFirst;
        if (_layerTo < _layerFrom || _layerTo > _layerLast) _layerTo = _layerLast;
    }

    /// <summary>打开 / 关闭分层查看。</summary>
    public void SetSliced(bool sliced, int? layer = null)
    {
        if (_proj is null) return;
        _sliced = sliced;
        if (sliced)
        {
            _layerFrom = Math.Clamp(layer ?? _layerFrom, _layerFirst, _layerLast);
            _layerTo = _layerFrom;
        }
        InvalidateAudit();
        AutoFit();
        LayerChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>只显示某一层（单层模式）。</summary>
    public void ShowLayer(int y)
    {
        if (_proj is null) return;
        _sliced = true;
        _layerFrom = _layerTo = Math.Clamp(y, _layerFirst, _layerLast);
        InvalidateAudit();
        AutoFit();
        LayerChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>显示 [from, to] 区间（to &lt; 0 表示到顶层）。</summary>
    public void ShowLayerRange(int from, int to)
    {
        if (_proj is null) return;
        _sliced = true;
        _layerFrom = Math.Clamp(Math.Min(from, to), _layerFirst, _layerLast);
        _layerTo = to < 0 ? _layerLast : Math.Clamp(Math.Max(from, to), _layerFrom, _layerLast);
        InvalidateAudit();
        AutoFit();
        LayerChanged?.Invoke();
        InvalidateVisual();
    }

    public void ShowAllLayers()
    {
        if (!_sliced) return;
        _sliced = false;
        InvalidateAudit();
        AutoFit();
        LayerChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>上一 / 下一层：单层模式时步进，全层模式时进入单层。</summary>
    public void StepLayer(int delta)
    {
        if (_proj is null) return;
        var current = _sliced ? _layerTo : _layerFirst;
        ShowLayer(current + delta);
    }

    /// <summary>自检用：当前实际画出来的面各属于哪个方块（坐标三元组）。</summary>
    internal List<(int X, int Y, int Z)> VisibleFaceOwners()
    {
        var list = new List<(int, int, int)>(Math.Min(_faces.Length, 200_000));
        foreach (var f in _faces)
            if (FaceVisible(f)) list.Add((f.X, f.Y, f.Z));
        return list;
    }

    /// <summary>某个面在当前分层状态下是否应该画出来（分层补面也走这里）。</summary>
    private bool FaceVisible(in PFace f)
    {
        if (f.Cut != 0)
        {
            if (!_sliced) return false;                 // 全层视图里它就是被挡住的，不该出现
            return f.Cut == 1 ? f.Y == _layerTo : f.Y == _layerFrom;
        }
        return !_sliced || (f.Y >= _layerFrom && f.Y <= _layerTo);
    }

    private void InvalidateAudit()
    {
        _auditKeyFrom = -1;
        _auditKeyTo = -1;
        _auditCols = _auditBlocks = _auditFaces = 0;
    }

    private void EnsureAudit()
    {
        if (_auditKeyFrom == _layerFrom && _auditKeyTo == _layerTo && _auditKeySliced == _sliced) return;
        var cols = new HashSet<(int X, int Z)>();
        var blocks = new HashSet<(int X, int Y, int Z)>();
        var faces = 0;
        foreach (var f in _faces)
        {
            if (!FaceVisible(f)) continue;
            faces++;
            cols.Add((f.X, f.Z));
            blocks.Add((f.X, f.Y, f.Z));
        }
        _auditCols = cols.Count;
        _auditBlocks = blocks.Count;
        _auditFaces = faces;
        _auditKeyFrom = _layerFrom;
        _auditKeyTo = _layerTo;
        _auditKeySliced = _sliced;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_proj is null) return;

        // 分层查看：上下键切层（自由视角下留给飞行）
        if (!_freeMode && e.Key is Key.Up or Key.Down)
        {
            StepLayer(e.Key == Key.Up ? 1 : -1);
            e.Handled = true;
            return;
        }
        if (!_freeMode) return;
        _keys.Add(e.Key);
        EnsureFlyTimer();
        e.Handled = true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // 窗口尺寸变了就重新算取景，内容不会一半在视口外
        if ((int)e.NewSize.Width == _fitW && (int)e.NewSize.Height == _fitH) return;
        AutoFit();
        InvalidateVisual();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        _keys.Remove(e.Key);
    }

    /// <summary>切换环绕 / 自由视角。自由视角可以 WASD 飞进结构内部，近处 1 格的面自动隐藏。</summary>
    public void SetFreeMode(bool free)
    {
        if (_freeMode == free || _proj is null) return;
        _freeMode = free;
        _keys.Clear();
        if (free)
        {
            // 从当前环绕方位“退后”到能看清全貌的位置
            double cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
            double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw);
            var dist = _radius * 1.9;
            _fx = _cx - cp * sy * dist;
            _fy = _cy + sp * dist;
            _fz = _cz + cp * cy * dist;
            _zoom = 1.0;
            Focus();
        }
        else
        {
            ResetView();
        }
        InvalidateVisual();
    }

    private void EnsureFlyTimer()
    {
        if (_flyTimer is not null) return;
        _flyTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => FlyTick());
        _flyTimer.Start();
    }

    private void FlyTick()
    {
        if (!_freeMode || _keys.Count == 0) return;

        double cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
        double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw);
        // 朝视线方向（进入场景的方向）与水平右手方向
        double fx = cp * sy, fy = -sp, fz = -cp * cy;
        double rx = cy, rz = sy;

        var dt = 0.016 * _flySpeed;
        double dx = 0, dy = 0, dz = 0;
        if (_keys.Contains(Key.W)) { dx += fx; dy += fy; dz += fz; }
        if (_keys.Contains(Key.S)) { dx -= fx; dy -= fy; dz -= fz; }
        if (_keys.Contains(Key.A)) { dx -= rx; dz -= rz; }
        if (_keys.Contains(Key.D)) { dx += rx; dz += rz; }
        if (_keys.Contains(Key.E) || _keys.Contains(Key.Space)) dy += 1;
        if (_keys.Contains(Key.Q) || _keys.Contains(Key.LeftShift)) dy -= 1;

        _fx += dx * dt;
        _fy += dy * dt;
        _fz += dz * dt;
        InvalidateVisual();
    }

    // ---------------------------------------------------------------- 几何

    private void BuildFaces()
    {
        _faces = Array.Empty<PFace>();
        _fallback = Array.Empty<uint>();
        Simplified = false;
        _bboxValid = false;
        _hasFit = false;
        _lyMinX = _lyMaxX = _lyMinZ = _lyMaxZ = _lyCount = Array.Empty<int>();
        _layerFirst = 0;
        _layerLast = -1;
        InvalidateAudit();

        var proj = _proj;
        if (proj is null || proj.Blocks.Length == 0) return;

        var palette = proj.Palette;
        var blocks = proj.Blocks;

        // 哪些方块会挡邻居的面
        _opaque = new bool[palette.Length + 1];
        for (var i = 0; i < palette.Length; i++) _opaque[i + 1] = BlockShape.IsOpaqueCube(palette[i]);

        // 流体分组：同种流体的相邻面要互相剔除，并整体半透明
        _fluidGroup = new int[palette.Length + 1];
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < palette.Length; i++)
        {
            var n = BlockShape.BaseName(palette[i]);
            if (BlockShape.Classify(palette[i]) != BlockKind.Fluid) { _fluidGroup[i + 1] = -1; continue; }
            if (!groups.TryGetValue(n, out var g)) { g = groups.Count; groups[n] = g; }
            _fluidGroup[i + 1] = g;
        }

        // 先按真实方块把每一层的范围算出来；空列 / 空层从一开始就不在数据里
        BuildLayerBounds(proj);
        InvalidateAudit();
        if (_layerLast < _layerFirst) return;

        if (!AggregateBounds(proj, _layerFirst, _layerLast,
                out var minX, out var minY, out var minZ,
                out var maxX, out var maxY, out var maxZ))
            return;

        _cx = (minX + maxX + 1) / 2.0;
        _cy = (minY + maxY + 1) / 2.0;
        _cz = (minZ + maxZ + 1) / 2.0;
        var dx = maxX + 1 - minX;
        var dy = maxY + 1 - minY;
        var dz = maxZ + 1 - minZ;
        _radius = Math.Max(1.5, 0.5 * Math.Sqrt((double)dx * dx + (double)dy * dy + (double)dz * dz));

        // 面数上限：太大就隔一格抽样，避免拖动时卡成幻灯片
        var estimate = (long)proj.SizeX * proj.SizeZ * 2 + (long)proj.SizeX * proj.SizeY * 2 + (long)proj.SizeZ * proj.SizeY * 2;
        var stride = 1;
        if (estimate > 1_600_000)
        {
            stride = 2;
            Simplified = true;
        }

        var list = new List<PFace>((int)Math.Clamp(proj.NonAirCount * 2, 64, 900_000));

        for (var y = 0; y < proj.SizeY; y += stride)
        {
            for (var z = 0; z < proj.SizeZ; z += stride)
            {
                var row = (y * proj.SizeZ + z) * proj.SizeX;
                for (var x = 0; x < proj.SizeX; x += stride)
                {
                    var v = blocks[row + x];
                    if (v == 0) continue;
                    if (stride > 1 && (x + 1 >= proj.SizeX || z + 1 >= proj.SizeZ || y + 1 >= proj.SizeY)) continue;

                    var name = v - 1 < palette.Length ? palette[v - 1] : "minecraft:stone";
                    var links = Links(proj, x, y, z, v);

                    // 流体要看正上方是不是同种流体，决定水位是 16/16 还是 14/16
                    var up = proj.At(x, y + 1, z);
                    if (up != 0 && _fluidGroup[up] >= 0 && _fluidGroup[up] == _fluidGroup[v])
                        links |= BlockShape.LinkUp;

                    _boxes.Clear();
                    BlockShape.Build(name, links, _boxes, out var cross);
                    if (_boxes.Count == 0 && !cross) continue;

                    EmitBlock(list, proj, x, y, z, v, cross);

                    if (list.Count > 1_400_000)
                    {
                        Simplified = true;
                        goto done;
                    }
                }
            }
        }

    done:
        _faces = list.ToArray();

        _fallback = new uint[palette.Length + 1];
        for (var i = 0; i < palette.Length; i++)
            _fallback[i + 1] = BlockTextures.FallbackColor(palette[i]);

        _depth = new double[_faces.Length];
        _sx = new float[_faces.Length * 4];
        _sy = new float[_faces.Length * 4];
    }

    private static readonly int[] Dx = { 1, -1, 0, 0, 0, 0 };
    private static readonly int[] Dy = { 0, 0, 1, -1, 0, 0 };
    private static readonly int[] Dz = { 0, 0, 0, 0, 1, -1 };

    /// <summary>栅栏、玻璃板这类要「连到邻居」，把四周能不能连算成位掩码。</summary>
    private int Links(Projection proj, int x, int y, int z, int self)
    {
        var m = 0;
        if (Connects(proj, x + 1, y, z, self)) m |= BlockShape.LinkPosX;
        if (Connects(proj, x - 1, y, z, self)) m |= BlockShape.LinkNegX;
        if (Connects(proj, x, y, z + 1, self)) m |= BlockShape.LinkPosZ;
        if (Connects(proj, x, y, z - 1, self)) m |= BlockShape.LinkNegZ;
        return m;
    }

    private bool Connects(Projection proj, int x, int y, int z, int self)
    {
        var n = proj.At(x, y, z);
        if (n == 0) return false;
        if (n == self) return true;
        return _opaque[n];
    }

    private void EmitBlock(List<PFace> list, Projection proj, int x, int y, int z, ushort pal, bool cross)
    {
        if (cross)
        {
            list.Add(new PFace { X = (ushort)x, Y = (ushort)y, Z = (ushort)z, Pal = pal, Dir = 6, P = 0, U0 = 0, V0 = 0, U1 = 16, V1 = 16, Ao = 0x03030303 });
            list.Add(new PFace { X = (ushort)x, Y = (ushort)y, Z = (ushort)z, Pal = pal, Dir = 7, P = 0, U0 = 0, V0 = 0, U1 = 16, V1 = 16, Ao = 0x03030303 });
            return;
        }

        for (var dir = 0; dir < 6; dir++)
        {
            var nb = proj.At(x + Dx[dir], y + Dy[dir], z + Dz[dir]);
            var neighborOpaque = nb != 0 && _opaque[nb];
            // 相邻是同种流体（水挨着水）：交界面不用画，不然半透明会叠出深色缝
            var neighborSameFluid = nb != 0 && _fluidGroup[nb] >= 0 && _fluidGroup[nb] == _fluidGroup[pal];

            for (var bi = 0; bi < _boxes.Count; bi++)
            {
                if (!FaceRect(_boxes[bi], dir, out var plane, out var u0, out var v0, out var u1, out var v1)) continue;

                // 邻居是实心整方块、这个面又正好贴在方块边界上 → 完全被挡住。
                // 但顶/底面要留一份「分层补面」：只看单层时上层不画，这张面必须补出来，
                // 否则中间层会变成一个空壳，看不到每层的真实形状。
                var cut = (byte)0;
                if (neighborOpaque && IsBoundary(plane, dir))
                {
                    if (dir == 2) cut = 1;
                    else if (dir == 3) cut = 2;
                    else continue;
                }
                if (neighborSameFluid && IsBoundary(plane, dir)) continue;

                // 同一个方块的其它盒子会挡住自己的一部分面（楼梯、栅栏的横杆）
                _rest.Clear();
                _rest.Add(new Rect16(u0, v0, u1, v1));
                for (var bj = 0; bj < _boxes.Count && _rest.Count > 0; bj++)
                {
                    if (bj == bi) continue;
                    if (!FaceRect(_boxes[bj], dir, out var op, out var ou0, out var ov0, out var ou1, out var ov1)) continue;
                    if (op != plane) continue;
                    SubtractAll(new Rect16(ou0, ov0, ou1, ov1));
                }

                var ao = IsBoundary(plane, dir)
                    ? AmbientAo(proj, x, y, z, dir, u0, v0, u1, v1)
                    : 0x03030303u;

                foreach (var r in _rest)
                {
                    if (r.Empty) continue;
                    list.Add(new PFace
                    {
                        X = (ushort)x, Y = (ushort)y, Z = (ushort)z, Pal = pal,
                        Dir = (byte)dir, P = (byte)plane,
                        U0 = (byte)r.U0, V0 = (byte)r.V0, U1 = (byte)r.U1, V1 = (byte)r.V1,
                        Cut = cut,
                        Ao = ao,
                    });
                }
            }
        }
    }

    private static bool IsBoundary(int plane, int dir) => dir switch
    {
        0 or 2 or 4 => plane == Unit,
        _ => plane == 0,
    };

    private static bool FaceRect(in BlockBox b, int dir, out int plane, out int u0, out int v0, out int u1, out int v1)
    {
        plane = u0 = v0 = u1 = v1 = 0;
        switch (dir)
        {
            case 0:
                if (b.W == 0) return false;
                plane = b.X + b.W; u0 = b.Z; u1 = b.Z + b.D; v0 = b.Y; v1 = b.Y + b.H; return true;
            case 1:
                if (b.W == 0) return false;
                plane = b.X; u0 = b.Z; u1 = b.Z + b.D; v0 = b.Y; v1 = b.Y + b.H; return true;
            case 2:
                if (b.H == 0) return false;
                plane = b.Y + b.H; u0 = b.X; u1 = b.X + b.W; v0 = b.Z; v1 = b.Z + b.D; return true;
            case 3:
                if (b.H == 0) return false;
                plane = b.Y; u0 = b.X; u1 = b.X + b.W; v0 = b.Z; v1 = b.Z + b.D; return true;
            case 4:
                if (b.D == 0) return false;
                plane = b.Z + b.D; u0 = b.X; u1 = b.X + b.W; v0 = b.Y; v1 = b.Y + b.H; return true;
            default:
                if (b.D == 0) return false;
                plane = b.Z; u0 = b.X; u1 = b.X + b.W; v0 = b.Y; v1 = b.Y + b.H; return true;
        }
    }

    /// <summary>把 _rest 里所有和 b 重叠的矩形挖掉。</summary>
    private void SubtractAll(in Rect16 b)
    {
        for (var i = _rest.Count - 1; i >= 0; i--)
        {
            var a = _rest[i];
            if (a.U1 <= b.U0 || a.U0 >= b.U1 || a.V1 <= b.V0 || a.V0 >= b.V1) continue;

            _rest.RemoveAt(i);
            if (a.U0 < b.U0) _rest.Add(new Rect16(a.U0, a.V0, b.U0, a.V1));
            if (a.U1 > b.U1) _rest.Add(new Rect16(b.U1, a.V0, a.U1, a.V1));
            var iu0 = Math.Max(a.U0, b.U0);
            var iu1 = Math.Min(a.U1, b.U1);
            if (a.V0 < b.V0) _rest.Add(new Rect16(iu0, a.V0, iu1, b.V0));
            if (a.V1 > b.V1) _rest.Add(new Rect16(iu0, b.V1, iu1, a.V1));
        }
    }

    // ---------------------------------------------------------------- AO

    /// <summary>面内 u 方向对应的世界轴：0=X 1=Y 2=Z。</summary>
    private static int UAxis(int dir) => dir is 0 or 1 ? 2 : 0;
    /// <summary>面内 v 方向对应的世界轴。</summary>
    private static int VAxis(int dir) => dir is 2 or 3 ? 2 : 1;

    private uint AmbientAo(Projection proj, int x, int y, int z, int dir, int u0, int v0, int u1, int v1)
    {
        var n = dir switch
        {
            0 => (1, 0, 0),
            1 => (-1, 0, 0),
            2 => (0, 1, 0),
            3 => (0, -1, 0),
            4 => (0, 0, 1),
            _ => (0, 0, -1),
        };

        var ua = UAxis(dir);
        var va = VAxis(dir);

        // 四个角：先 (u0,v0) (u1,v0) (u1,v1) (u0,v1)
        Span<int> cu = stackalloc int[4] { u0, u1, u1, u0 };
        Span<int> cv = stackalloc int[4] { v0, v0, v1, v1 };

        uint packed = 0;
        for (var i = 0; i < 4; i++)
        {
            var du = cu[i] == u0 ? -1 : 1;
            var dv = cv[i] == v0 ? -1 : 1;

            var s1 = Solid(proj, x, y, z, n, ua, du);
            var s2 = Solid(proj, x, y, z, n, va, dv);
            var cr = Solid2(proj, x, y, z, n, ua, du, va, dv);

            var ao = s1 && s2 ? 0 : 3 - (s1 ? 1 : 0) - (s2 ? 1 : 0) - (cr ? 1 : 0);
            packed |= (uint)Math.Clamp(ao, 0, 3) << (i * 8);
        }
        return packed;
    }

    private bool Solid(Projection proj, int x, int y, int z, (int dx, int dy, int dz) n, int axis, int step)
    {
        var ox = n.dx; var oy = n.dy; var oz = n.dz;
        if (axis == 0) ox += step; else if (axis == 1) oy += step; else oz += step;
        var v = proj.At(x + ox, y + oy, z + oz);
        return v != 0 && _opaque[v];
    }

    private bool Solid2(Projection proj, int x, int y, int z, (int dx, int dy, int dz) n, int ax1, int s1, int ax2, int s2)
    {
        var ox = n.dx; var oy = n.dy; var oz = n.dz;
        if (ax1 == 0) ox += s1; else if (ax1 == 1) oy += s1; else oz += s1;
        if (ax2 == 0) ox += s2; else if (ax2 == 1) oy += s2; else oz += s2;
        var v = proj.At(x + ox, y + oy, z + oz);
        return v != 0 && _opaque[v];
    }

    // ---------------------------------------------------------------- 交互

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _dragging = true;
        _pressed = true;
        _pressPos = e.GetPosition(this);
        _last = _pressPos;
        e.Pointer.Capture(this);
        Focus();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        var p = e.GetPosition(this);
        _yaw += (p.X - _last.X) * 0.010;
        _pitch = Math.Clamp(_pitch + (p.Y - _last.Y) * 0.007, -1.45, 1.45);
        _last = p;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            var p = e.GetPosition(this);
            var dx = p.X - _pressPos.X;
            var dy = p.Y - _pressPos.Y;

            if (_pressed && dx * dx + dy * dy < 16)
            {
                // 几乎没动：这是点击，不是拖动 → 拾取方块
                var hit = PickAt(p);
                if (hit is { } h)
                {
                    _anchor = _proj!.Index(h.X, h.Y, h.Z);
                    var mod = e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(KeyModifiers.Control);
                    if (!mod) _selected.Clear();
                    _selected.Add(_anchor.Value);
                    SelectionChanged?.Invoke();
                }
                else if (_selected.Count > 0)
                {
                    _selected.Clear();
                    _anchor = null;
                    SelectionChanged?.Invoke();
                }
                InvalidateVisual();
            }
            else
            {
                InvalidateVisual();   // 松手后按高倍超采样重画一次
            }
        }
        _dragging = false;
        _pressed = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_freeMode)
        {
            _flySpeed = Math.Clamp(_flySpeed * (1 + e.Delta.Y * 0.18), 0.8, 120);
        }
        else
        {
            _zoom = Math.Clamp(_zoom * (1 + e.Delta.Y * 0.12), 0.15, 8.0);
        }
        InvalidateVisual();
        e.Handled = true;
    }

    // ---------------------------------------------------------------- 拾取

    /// <summary>
    /// 渲染 / 拾取共用的投影参数。正交投影下 "距离" 体现为每格多少像素：
    /// 按当前视口尺寸现算一次取景，窗口多大内容都正好塞满，不会被裁掉也不会缩成一小团。
    /// </summary>
    private void GetViewParams(int w, int h, out double scale, out double ox, out double oy,
        out double camX, out double camY, out double camZ)
    {
        (camX, camY, camZ) = CameraPos();
        if (_freeMode)
        {
            scale = Math.Min(w, h) * 0.5 * 0.96 * _zoom / Math.Max(1.5, _radius);
            ox = w / 2.0;
            oy = h / 2.0;
            return;
        }

        // 页面刚打开时控件还没量出尺寸，AutoFit 只存了包围盒；这里按真实视口现算，保证永远是居中的
        if (!_bboxValid) AutoFit(w, h);
        if (!_bboxValid)
        {
            scale = Math.Min(w, h) * 0.5 * 0.96 * _zoom / Math.Max(1.5, _radius);
            ox = w / 2.0;
            oy = h / 2.0;
            return;
        }

        var fit = CameraFit.Compute(_bboxMinX, _bboxMinY, _bboxMinZ, _bboxMaxX + 1, _bboxMaxY + 1, _bboxMaxZ + 1,
            _yaw, _pitch, CameraFit.DefaultFov, w, h);
        _fit = fit;
        _fitW = w;
        _fitH = h;
        _hasFit = true;
        scale = fit.Scale * _zoom;
        ox = w / 2.0 - fit.CenterOffsetX * scale;
        oy = h / 2.0 + fit.CenterOffsetY * scale;
    }

    /// <summary>
    /// 屏幕坐标 → 世界射线（把渲染用的正交变换反过来算）→ 体素 DDA，
    /// 返回鼠标指中的第一个非空气方块。
    /// </summary>
    private (int X, int Y, int Z)? PickAt(Point p)
    {
        var proj = _proj;
        if (proj is null || proj.Blocks.Length == 0) return null;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 16 || h < 16) return null;

        double cy = Math.Cos(_yaw), sy = Math.Sin(_yaw);
        double cp = Math.Cos(_pitch), sp = Math.Sin(_pitch);
        GetViewParams((int)w, (int)h, out var scale, out var ox, out var oy,
            out var camX, out var camY, out var camZ);

        var x1 = (p.X - ox) / scale;
        var y1 = (oy - p.Y) / scale;

        // 渲染变换的逆：相机空间 (x1, y1, s) → 世界偏移
        //   z1 = s·cp − y1·sp; X = x1·cy − z1·sy; Y = y1·cp + s·sp; Z = x1·sy + z1·cy
        // 射线沿 s 减小的方向进入场景。
        var s0 = (_hasFit ? Math.Max(_radius * 2, _fit.Distance * 2) : _radius * 2) + 8;
        var z1 = s0 * cp - y1 * sp;
        var oX = x1 * cy - z1 * sy + camX;
        var oY = y1 * cp + s0 * sp + camY;
        var oZ = x1 * sy + z1 * cy + camZ;

        var dX = cp * sy;
        var dY = -sp;
        var dZ = -cp * cy;

        return VoxelRaycast(proj, oX, oY, oZ, dX, dY, dZ);
    }

    /// <summary>
    /// 环绕视角的旋转中心必须跟着当前取景包围盒走：只看某一层时层中心通常不等于整栋楼的中心，
    /// 继续用整栋楼的中心会让这一层在屏幕上偏出去（取景算的是层中心）。
    /// </summary>
    private (double X, double Y, double Z) CameraPos()
    {
        if (_freeMode) return (_fx, _fy, _fz);
        if (_bboxValid)
            return ((_bboxMinX + _bboxMaxX + 1) * 0.5,
                    (_bboxMinY + _bboxMaxY + 1) * 0.5,
                    (_bboxMinZ + _bboxMaxZ + 1) * 0.5);
        return (_cx, _cy, _cz);
    }

    /// <summary>Amanatides–Woo 体素步进：沿射线找第一个非空气方块。</summary>
    internal static (int X, int Y, int Z)? VoxelRaycast(Projection proj,
        double ox, double oy, double oz, double dx, double dy, double dz)
    {
        var x = (int)Math.Floor(ox);
        var y = (int)Math.Floor(oy);
        var z = (int)Math.Floor(oz);

        const double eps = 1e-9;
        var stepX = dx > eps ? 1 : dx < -eps ? -1 : 0;
        var stepY = dy > eps ? 1 : dy < -eps ? -1 : 0;
        var stepZ = dz > eps ? 1 : dz < -eps ? -1 : 0;

        var tDx = stepX != 0 ? Math.Abs(1 / dx) : double.MaxValue;
        var tDy = stepY != 0 ? Math.Abs(1 / dy) : double.MaxValue;
        var tDz = stepZ != 0 ? Math.Abs(1 / dz) : double.MaxValue;

        var tMaxX = stepX != 0 ? ((stepX > 0 ? x + 1 - ox : ox - x) * tDx) : double.MaxValue;
        var tMaxY = stepY != 0 ? ((stepY > 0 ? y + 1 - oy : oy - y) * tDy) : double.MaxValue;
        var tMaxZ = stepZ != 0 ? ((stepZ > 0 ? z + 1 - oz : oz - z) * tDz) : double.MaxValue;

        var maxT = 4 * (proj.SizeX + proj.SizeY + proj.SizeZ) + 64;

        for (var t = 0.0; t < maxT;)
        {
            if (x >= 0 && y >= 0 && z >= 0 && x < proj.SizeX && y < proj.SizeY && z < proj.SizeZ
                && proj.Blocks[(y * proj.SizeZ + z) * proj.SizeX + x] != 0)
                return (x, y, z);

            if (tMaxX < tMaxY && tMaxX < tMaxZ) { x += stepX; t = tMaxX; tMaxX += tDx; }
            else if (tMaxY < tMaxZ) { y += stepY; t = tMaxY; tMaxY += tDy; }
            else { z += stepZ; t = tMaxZ; tMaxZ += tDz; }

            // 早停：射线已经离开包围盒且正在远离
            if ((x < -2 && stepX < 0) || (y < -2 && stepY < 0) || (z < -2 && stepZ < 0)) break;
            if ((x > proj.SizeX + 1 && stepX > 0) || (y > proj.SizeY + 1 && stepY > 0) || (z > proj.SizeZ + 1 && stepZ > 0)) break;
        }
        return null;
    }

    // ---------------------------------------------------------------- 编辑

    /// <summary>把选中的所有方块换成同一种。空格用 "minecraft:air"。</summary>
    public void ReplaceSelected(string block)
    {
        var proj = _proj;
        if (proj is null || _selected.Count == 0) return;

        var palIdx = proj.AddPalette(block);
        var v = (ushort)(palIdx + 1);

        var idx = new int[_selected.Count];
        var old = new ushort[_selected.Count];
        var i = 0;
        foreach (var s in _selected)
        {
            idx[i] = s;
            old[i] = proj.Blocks[s];
            proj.Blocks[s] = v;
            i++;
        }
        _undo.Add((idx, old));
        if (_undo.Count > 60) _undo.RemoveAt(0);

        proj.RebuildCounts();
        BuildFaces();
        InvalidateVisual();
        ModelEdited?.Invoke();
        SelectionChanged?.Invoke();
    }

    /// <summary>把最后点中的那一类的所有方块全部选中。</summary>
    public int SelectAllOfType()
    {
        var proj = _proj;
        if (proj is null || _anchor is not { } a) return 0;
        var x = a % proj.SizeX;
        var z = a / proj.SizeX % proj.SizeZ;
        var y = a / (proj.SizeX * proj.SizeZ);
        var name = proj.BlockName(x, y, z);
        if (name is null) return 0;

        var baseName = BlockShape.BaseName(name);
        _selected.Clear();
        for (var i = 0; i < proj.Blocks.Length; i++)
        {
            var v = proj.Blocks[i];
            if (v == 0) continue;
            var n = v - 1 < proj.Palette.Length ? proj.Palette[v - 1] : "";
            if (string.Equals(BlockShape.BaseName(n), baseName, StringComparison.Ordinal))
                _selected.Add(i);
        }
        SelectionChanged?.Invoke();
        InvalidateVisual();
        return _selected.Count;
    }

    public void ClearSelection()
    {
        if (_selected.Count == 0 && _anchor is null) return;
        _selected.Clear();
        _anchor = null;
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public bool Undo()
    {
        var proj = _proj;
        if (proj is null || _undo.Count == 0) return false;

        var (idx, old) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        for (var i = 0; i < idx.Length; i++) proj.Blocks[idx[i]] = old[i];

        proj.RebuildCounts();
        BuildFaces();
        InvalidateVisual();
        ModelEdited?.Invoke();
        SelectionChanged?.Invoke();
        return true;
    }

    // ---------------------------------------------------------------- 渲染

    private static readonly double[] Shade = { 0.80, 0.80, 1.00, 0.52, 0.90, 0.90 };
    private static readonly double[] AoShade = { 0.58, 0.74, 0.88, 1.00 };

    public override void Render(DrawingContext ctx)
    {
        var w = (int)Bounds.Width;
        var h = (int)Bounds.Height;
        if (w < 16 || h < 16) return;

        if (_proj is null || _faces.Length == 0)
        {
            ctx.DrawRectangle(Ui.Res("Panel2Brush"), null, new Rect(0, 0, w, h), 12, 12);
            var text = new FormattedText(
                "还没有打开投影。点上面的「打开投影文件」，或者把 .litematic 拖进窗口。",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"),
                12.5,
                Ui.Res("TextMutedBrush"));
            ctx.DrawText(text, new Point(20, h / 2.0 - 10));
            return;
        }

        var bmp = Rasterize(w, h);
        if (bmp is not null) ctx.DrawImage(bmp, new Rect(0, 0, w, h));
    }

    private WriteableBitmap? Rasterize(int w, int h)
    {
        var sw = Environment.GetEnvironmentVariable("QC_PROJ_DEBUG") == "1" ? System.Diagnostics.Stopwatch.StartNew() : null;
        // 拖动时降采样保流畅，停下来再按高倍超采样重画一次
        var ss = _dragging ? 1 : (_faces.Length > 500_000 ? 1 : 2);
        var bw = w * ss;
        var bh = h * ss;

        var need = bw * bh * 4;
        if (_buf.Length != need) _buf = new byte[need];
        Array.Clear(_buf);

        if (_bmp is null || _bmpSize.Width != bw || _bmpSize.Height != bh)
        {
            _bmp?.Dispose();
            _bmp = new WriteableBitmap(new PixelSize(bw, bh), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _bmpSize = new PixelSize(bw, bh);
        }

        var proj = _proj!;
        var cy = Math.Cos(_yaw);
        var sy = Math.Sin(_yaw);
        var cp = Math.Cos(_pitch);
        var sp = Math.Sin(_pitch);

        GetViewParams(bw, bh, out var scale, out var ox, out var oy, out var camX, out var camY, out var camZ);

        var count = _faces.Length;
        Span<double> qx = stackalloc double[4];
        Span<double> qy = stackalloc double[4];
        Span<double> qz = stackalloc double[4];
        Span<double> qu = stackalloc double[4];
        Span<double> qv = stackalloc double[4];

        for (var i = 0; i < count; i++)
        {
            Quad(_faces[i], qx, qy, qz, qu, qv);
            var baseIndex = i * 4;

            double d0, d1, d2, d3;
            Project(qx[0] - camX, qy[0] - camY, qz[0] - camZ, cy, sy, cp, sp, ox, oy, scale, out _sx[baseIndex + 0], out _sy[baseIndex + 0], out d0);
            Project(qx[1] - camX, qy[1] - camY, qz[1] - camZ, cy, sy, cp, sp, ox, oy, scale, out _sx[baseIndex + 1], out _sy[baseIndex + 1], out d1);
            Project(qx[2] - camX, qy[2] - camY, qz[2] - camZ, cy, sy, cp, sp, ox, oy, scale, out _sx[baseIndex + 2], out _sy[baseIndex + 2], out d2);
            Project(qx[3] - camX, qy[3] - camY, qz[3] - camZ, cy, sy, cp, sp, ox, oy, scale, out _sx[baseIndex + 3], out _sy[baseIndex + 3], out d3);

            _depth[i] = (d0 + d1 + d2 + d3) * 0.25;
        }

        // 画家算法：远的先画（depth 越小越远）
        if (Environment.GetEnvironmentVariable("QC_PROJ_DEBUG") == "1")
        {
            double minSx = 1e9, maxSx = -1e9, minSy = 1e9, maxSy = -1e9;
            for (var i = 0; i < _sx.Length; i++)
            {
                if (_sx[i] < minSx) minSx = _sx[i];
                if (_sx[i] > maxSx) maxSx = _sx[i];
                if (_sy[i] < minSy) minSy = _sy[i];
                if (_sy[i] > maxSy) maxSy = _sy[i];
            }
            Core.Log.Info("Proj", $"buf={bw}x{bh} radius={_radius:0.###} scale={scale:0.###} center=({_cx},{_cy},{_cz}) screen=({minSx:0},{minSy:0})-({maxSx:0},{maxSy:0}) faces={count} simplify={Simplified}");
        }

        if (_sortIndex.Length != count)
        {
            _sortIndex = new int[count];
            for (var i = 0; i < count; i++) _sortIndex[i] = i;
        }
        Array.Sort(_sortIndex, (a, b) => _depth[a].CompareTo(_depth[b]));

        foreach (var i in _sortIndex)
        {
            // 自由视角：距离相机 0.5 格以内的面不画（正交投影没有近裁剪面，
            // 不裁的话身后的墙会盖满整个屏幕，也没法看清结构内部）
            if (_freeMode && _depth[i] > 0.5) continue;

            var f = _faces[i];

            // 分层查看：只画 [layerFrom, layerTo] 里真实存在的方块面。
            // 空层、切片外的方块一律不画 —— 不会再出现「数据里没有的格子」。
            if (!FaceVisible(f)) continue;

            var baseIndex = i * 4;
            var x0 = _sx[baseIndex + 0]; var y0 = _sy[baseIndex + 0];
            var x1 = _sx[baseIndex + 1]; var y1 = _sy[baseIndex + 1];
            var x2 = _sx[baseIndex + 2]; var y2 = _sy[baseIndex + 2];
            var x3 = _sx[baseIndex + 3]; var y3 = _sy[baseIndex + 3];

            // 屏幕空间面积接近 0 说明这个面完全侧对镜头，画了也只是一条线
            var area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(area) < 0.05) continue;

            var name = f.Pal - 1 < proj.Palette.Length ? proj.Palette[f.Pal - 1] : "minecraft:stone";
            var face = f.Dir is 6 or 7 ? 2 : f.Dir;
            var tex = _textures?.Get(name, face);
            var light = f.Dir is 6 or 7 ? 0.88 : Shade[f.Dir];

            var s0 = light * AoShade[(int)(f.Ao & 3)];
            var s1 = light * AoShade[(int)((f.Ao >> 8) & 3)];
            var s2 = light * AoShade[(int)((f.Ao >> 16) & 3)];
            var s3 = light * AoShade[(int)((f.Ao >> 24) & 3)];

            Uv(f, qu, qv);
            var alphaMul = _fluidGroup[f.Pal] >= 0 ? 0.8 : 1.0;   // 水和岩浆整体半透明
            if (tex is not null)
            {
                var tint = BlockTextures.TintOf(name);
                var tr = ((tint >> 16) & 0xFF) / 255.0;
                var tg = ((tint >> 8) & 0xFF) / 255.0;
                var tb = (tint & 0xFF) / 255.0;

                FillTri(bw, bh, x0, y0, x1, y1, x2, y2, qu[0], qv[0], qu[1], qv[1], qu[2], qv[2], tex, s0, s1, s2, tr, tg, tb, alphaMul);
                FillTri(bw, bh, x0, y0, x2, y2, x3, y3, qu[0], qv[0], qu[2], qv[2], qu[3], qv[3], tex, s0, s2, s3, tr, tg, tb, alphaMul);
            }
            else
            {
                var argb = _fallback[f.Pal];
                FillTriSolid(bw, bh, x0, y0, x1, y1, x2, y2, argb, (s0 + s1 + s2) / 3, alphaMul);
                FillTriSolid(bw, bh, x0, y0, x2, y2, x3, y3, argb, (s0 + s2 + s3) / 3, alphaMul);
            }
        }

        // 选中方块描边：最后点中的画黄框，批量选中的画白框（太多就只画黄框）
        if (_selected.Count > 0)
        {
            foreach (var s in _selected)
            {
                var x = s % proj.SizeX;
                var z = s / proj.SizeX % proj.SizeZ;
                var y = s / (proj.SizeX * proj.SizeZ);
                var isAnchor = s == _anchor;
                if (!isAnchor && _selected.Count > 4000) continue;
                DrawVoxelOutline(bw, bh, x, y, z, cy, sy, cp, sp, ox, oy, scale, camX, camY, camZ,
                    (byte)255, isAnchor ? (byte)205 : (byte)245, isAnchor ? (byte)55 : (byte)245);
            }
        }

        using (var fb = _bmp.Lock())
        {
            var stride = fb.RowBytes;
            var row = bw * 4;
            for (var y = 0; y < bh; y++)
                System.Runtime.InteropServices.Marshal.Copy(_buf, y * row, fb.Address + y * stride, row);
        }

        if (Environment.GetEnvironmentVariable("QC_PROJ_DEBUG") == "1")
        {
            Core.Log.Info("Proj", $"rasterize {bw}x{bh} ss={ss} 用时 {sw!.ElapsedMilliseconds} ms");

            // 只有显式给了路径才落盘，否则每帧往临时目录写一张大图既慢又吵
            var dump = Environment.GetEnvironmentVariable("QC_PROJ_DUMP");
            if (string.IsNullOrWhiteSpace(dump)) return _bmp;
            try
            {
                using var fs = File.Create(dump);
                using var bw2 = new BinaryWriter(fs);
                bw2.Write(bw);
                bw2.Write(bh);
                bw2.Write(_buf, 0, _buf.Length);
            }
            catch (Exception ex) { Core.Log.Warn("Proj", "dump 失败：" + ex.Message); }
        }

        return _bmp;
    }

    /// <summary>纹理坐标：和角点顺序一一对应。</summary>
    private static void Uv(in PFace f, Span<double> qu, Span<double> qv)
    {
        if (f.Dir is 6 or 7)
        {
            qu[0] = 0; qv[0] = 1;
            qu[1] = 1; qv[1] = 1;
            qu[2] = 1; qv[2] = 0;
            qu[3] = 0; qv[3] = 0;
            return;
        }

        double u0 = f.U0 / (double)Unit, u1 = f.U1 / (double)Unit;
        double v0 = f.V0 / (double)Unit, v1 = f.V1 / (double)Unit;

        qu[0] = u0; qu[1] = u1; qu[2] = u1; qu[3] = u0;
        // 侧面与底面要翻一下 v，否则贴图上下颠倒（楼梯、砖缝会很明显）
        if (f.Dir == 2)
        {
            qv[0] = v0; qv[1] = v0; qv[2] = v1; qv[3] = v1;
        }
        else
        {
            qv[0] = 1 - v0; qv[1] = 1 - v0; qv[2] = 1 - v1; qv[3] = 1 - v1;
        }
    }

    /// <summary>取一个面的四个角（世界坐标）。</summary>
    private static void Quad(in PFace f, Span<double> qx, Span<double> qy, Span<double> qz, Span<double> qu, Span<double> qv)
    {
        var bx = (double)f.X;
        var by = (double)f.Y;
        var bz = (double)f.Z;

        if (f.Dir is 6 or 7)
        {
            // 交叉植物：两片从方块侧边斜穿到对角的竖面
            const double lo = 2 / 16.0, hi = 14 / 16.0;
            if (f.Dir == 6)
            {
                qx[0] = bx + lo; qy[0] = by; qz[0] = bz + lo;
                qx[1] = bx + hi; qy[1] = by; qz[1] = bz + hi;
                qx[2] = bx + hi; qy[2] = by + 1; qz[2] = bz + hi;
                qx[3] = bx + lo; qy[3] = by + 1; qz[3] = bz + lo;
            }
            else
            {
                qx[0] = bx + lo; qy[0] = by; qz[0] = bz + hi;
                qx[1] = bx + hi; qy[1] = by; qz[1] = bz + lo;
                qx[2] = bx + hi; qy[2] = by + 1; qz[2] = bz + lo;
                qx[3] = bx + lo; qy[3] = by + 1; qz[3] = bz + hi;
            }
            qu[0] = 0; qv[0] = 1;
            qu[1] = 1; qv[1] = 1;
            qu[2] = 1; qv[2] = 0;
            qu[3] = 0; qv[3] = 0;
            return;
        }

        var p = f.P / (double)Unit;
        double u0 = f.U0 / (double)Unit, u1 = f.U1 / (double)Unit;
        double v0 = f.V0 / (double)Unit, v1 = f.V1 / (double)Unit;

        for (var i = 0; i < 4; i++)
        {
            var u = i is 0 or 3 ? u0 : u1;
            var v = i is 0 or 1 ? v0 : v1;

            switch (f.Dir)
            {
                case 0: case 1:
                    qx[i] = bx + p; qz[i] = bz + u; qy[i] = by + v; break;
                case 2: case 3:
                    qy[i] = by + p; qx[i] = bx + u; qz[i] = bz + v; break;
                default:
                    qz[i] = bz + p; qx[i] = bx + u; qy[i] = by + v; break;
            }

            qu[i] = u;
            // 侧面与底面要翻一下 v，否则贴图上下颠倒（楼梯、砖缝会很明显）
            qv[i] = f.Dir == 2 ? v : 1 - v;
        }
    }

    private static void Project(double x, double y, double z, double cy, double sy, double cp, double sp,
        double ox, double oy, double scale, out float sx, out float sy2, out double depth)
    {
        var x1 = x * cy + z * sy;
        var z1 = -x * sy + z * cy;
        var y1 = y * cp - z1 * sp;
        var z2 = y * sp + z1 * cp;

        sx = (float)(ox + x1 * scale);
        sy2 = (float)(oy - y1 * scale);
        depth = z2;
    }

    // ---------------------------------------------------------------- 填充

    private void FillTri(int w, int h, float ax, float ay, float bx, float by, float cx2, float cy2,
        double ua, double va, double ub, double vb, double uc, double vc, BlockTex tex,
        double sa, double sb, double sc, double tr, double tg, double tb, double alphaMul = 1.0)
    {
        var minX = (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx2)));
        var maxX = (int)Math.Ceiling(Math.Max(ax, Math.Max(bx, cx2)));
        var minY = (int)Math.Floor(Math.Min(ay, Math.Min(by, cy2)));
        var maxY = (int)Math.Ceiling(Math.Max(ay, Math.Max(by, cy2)));
        if (minX < 0) minX = 0;
        if (minY < 0) minY = 0;
        if (maxX > w - 1) maxX = w - 1;
        if (maxY > h - 1) maxY = h - 1;
        if (minX > maxX || minY > maxY) return;

        var den = (by - cy2) * (ax - cx2) + (cx2 - bx) * (ay - cy2);
        if (Math.Abs(den) < 1e-6) return;
        var inv = 1.0 / den;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5;
            var row = y * w * 4;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5;
                var w0 = ((by - cy2) * (px - cx2) + (cx2 - bx) * (py - cy2)) * inv;
                var w1 = ((cy2 - ay) * (px - cx2) + (ax - cx2) * (py - cy2)) * inv;
                var w2 = 1.0 - w0 - w1;
                if (w0 < -0.001 || w1 < -0.001 || w2 < -0.001) continue;

                var color = tex.Sample(w0 * ua + w1 * ub + w2 * uc, w0 * va + w1 * vb + w2 * vc);
                if (color == 0) continue;

                var shade = w0 * sa + w1 * sb + w2 * sc;
                var r = (byte)Math.Min(255, ((color >> 16) & 0xFF) * shade * tr);
                var g = (byte)Math.Min(255, ((color >> 8) & 0xFF) * shade * tg);
                var b = (byte)Math.Min(255, (color & 0xFF) * shade * tb);

                var alpha = (byte)((color >> 24) * alphaMul);
                if (alpha >= 250) WritePixel(row + x * 4, b, g, r);
                else BlendPixel(row + x * 4, b, g, r, alpha / 255.0);
            }
        }
    }

    private void FillTriSolid(int w, int h, float ax, float ay, float bx, float by, float cx2, float cy2, uint argb, double shade, double alphaMul = 1.0)
    {
        var minX = (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx2)));
        var maxX = (int)Math.Ceiling(Math.Max(ax, Math.Max(bx, cx2)));
        var minY = (int)Math.Floor(Math.Min(ay, Math.Min(by, cy2)));
        var maxY = (int)Math.Ceiling(Math.Max(ay, Math.Max(by, cy2)));
        if (minX < 0) minX = 0;
        if (minY < 0) minY = 0;
        if (maxX > w - 1) maxX = w - 1;
        if (maxY > h - 1) maxY = h - 1;
        if (minX > maxX || minY > maxY) return;

        var den = (by - cy2) * (ax - cx2) + (cx2 - bx) * (ay - cy2);
        if (Math.Abs(den) < 1e-6) return;
        var inv = 1.0 / den;

        var r = (byte)Math.Min(255, ((argb >> 16) & 0xFF) * shade);
        var g = (byte)Math.Min(255, ((argb >> 8) & 0xFF) * shade);
        var b = (byte)Math.Min(255, (argb & 0xFF) * shade);

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5;
            var row = y * w * 4;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5;
                var w0 = ((by - cy2) * (px - cx2) + (cx2 - bx) * (py - cy2)) * inv;
                var w1 = ((cy2 - ay) * (px - cx2) + (ax - cx2) * (py - cy2)) * inv;
                var w2 = 1.0 - w0 - w1;
                if (w0 < -0.001 || w1 < -0.001 || w2 < -0.001) continue;
                if (alphaMul >= 1.0) WritePixel(row + x * 4, b, g, r);
                else BlendPixel(row + x * 4, b, g, r, alphaMul);
            }
        }
    }

    // ---------------------------------------------------------------- 描边

    /// <summary>在渲染缓冲上画一个体素的 12 条棱。</summary>
    private void DrawVoxelOutline(int w, int h, int bx, int by, int bz,
        double cy, double sy, double cp, double sp, double ox, double oy, double scale,
        double camX, double camY, double camZ, byte r, byte g, byte b)
    {
        Span<float> px = stackalloc float[8];
        Span<float> py = stackalloc float[8];
        for (int i = 0, n = 0; i < 8; i++)
        {
            var x = bx + (i & 1);
            var y = by + ((i >> 1) & 1);
            var z = bz + ((i >> 2) & 1);
            Project(x - camX, y - camY, z - camZ, cy, sy, cp, sp, ox, oy, scale, out px[n], out py[n], out _);
            n++;
        }

        ReadOnlySpan<int> edges = stackalloc int[24]
        {
            0,1, 2,3, 4,5, 6,7,       // 沿 X 的四条
            0,2, 1,3, 4,6, 5,7,       // 沿 Y 的四条
            0,4, 1,5, 2,6, 3,7,       // 沿 Z 的四条
        };
        for (var i = 0; i < edges.Length; i += 2)
            DrawLine(w, h, px[edges[i]], py[edges[i]], px[edges[i + 1]], py[edges[i + 1]], r, g, b);
    }

    private void DrawLine(int w, int h, float x0, float y0, float x1, float y1, byte r, byte g, byte b)
    {
        // 1px 的整数像素线在斜边上会走出锯齿，看起来就像「框歪了」；
        // 这里取「中心像素实色 + 两侧半透明」的 2px 软边，斜线也能读成一条直线。
        var steps = (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))) + 1;
        var horizontal = Math.Abs(x1 - x0) >= Math.Abs(y1 - y0);
        for (var i = 0; i <= steps; i++)
        {
            var t = i / (double)steps;
            var fx = x0 + (x1 - x0) * t;
            var fy = y0 + (y1 - y0) * t;
            var x = (int)Math.Round(fx);
            var y = (int)Math.Round(fy);
            Plot(x, y, r, g, b, 1.0);
            if (horizontal) Plot(x, y - 1, r, g, b, 0.45);
            else Plot(x - 1, y, r, g, b, 0.45);
        }

        void Plot(int x, int y, byte r2, byte g2, byte b2, double alpha)
        {
            if (x < 0 || y < 0 || x >= w || y >= h) return;
            var idx = y * w * 4 + x * 4;
            if (alpha >= 1.0) { _buf[idx] = b2; _buf[idx + 1] = g2; _buf[idx + 2] = r2; _buf[idx + 3] = 255; }
            else BlendPixel(idx, b2, g2, r2, alpha);
        }
    }

    private void WritePixel(int i, byte b, byte g, byte r)
    {
        _buf[i] = b;
        _buf[i + 1] = g;
        _buf[i + 2] = r;
        _buf[i + 3] = 255;
    }

    private void BlendPixel(int i, byte b, byte g, byte r, double a)
    {
        if (_buf[i + 3] == 0)
        {
            WritePixel(i, b, g, r);
            return;
        }
        _buf[i] = (byte)(_buf[i] * (1 - a) + b * a);
        _buf[i + 1] = (byte)(_buf[i + 1] * (1 - a) + g * a);
        _buf[i + 2] = (byte)(_buf[i + 2] * (1 - a) + r * a);
        _buf[i + 3] = 255;
    }

    /// <summary>控件离开可视树时释放位图缓存，避免换页面后留着一大块非托管内存。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bmp?.Dispose();
        _bmp = null;
    }
}
