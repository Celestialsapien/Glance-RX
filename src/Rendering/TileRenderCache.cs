// Glance-RX - a high-performance PDF reader
// Copyright (C) 2026 Adrian
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.
// SPDX-License-Identifier: AGPL-3.0
//
// Portions derived from Sumatra PDF (GPL-3.0), Copyright (C) the Sumatra PDF
// authors - https://www.sumatrapdfreader.org/. The rendering kernel
// (TileRenderCache) is a 1:1 port of sumatrapdf-master/src/RenderCache.{h,cpp}.

using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;

namespace GlanceRX.Rendering;

// ============================================================================
// TileRenderCache — 1:1 port of sumatrapdf-master/src/RenderCache.{h,cpp}
//     ⚠ 踩过：会出现"右侧缺失 + 发糊 + 瓦片错位"三个症状。

internal static class TileRenderDelay
{
    public const int Undefined = int.MaxValue - 1;
    public const int Failed = int.MaxValue - 2;
}

internal readonly struct TilePosition : IEquatable<TilePosition>
{
    public const ushort InvalidRes = ushort.MaxValue;
    public TilePosition(ushort res, ushort row, ushort col) { Res = res; Row = row; Col = col; }
    public ushort Res { get; }
    public ushort Row { get; }
    public ushort Col { get; }
    public bool Equals(TilePosition other) => Res == other.Res && Row == other.Row && Col == other.Col;
    public override bool Equals(object? o) => o is TilePosition t && Equals(t);
    public override int GetHashCode() => (Res << 16) ^ (Row << 8) ^ Col;
}

/// <summary>RenderCache.h BitmapCacheEntry：一块已渲染瓦片（CPU 位图为真身； Gpu 是 Glance 外壳的 Win2D 必需物，惰性创建、随条目释放）。</summary>
internal sealed class BitmapCacheEntry
{
    public object Dm = null!;
    public int PageNo;
    public int Rotation;
    public float Zoom;
    public TilePosition Tile;

    // ---- Pixmap* 对应物：native BGRA 缓冲（stride=W*4）----
    // ⚠ 与 Sumatra 1:1 的关键：Sumatra 的瓦片像素是 MuPDF 分配的 native Pixmap，
    public IntPtr Pixels;
    public int PixelsLen;                          // memory_free 所需长度（= BitmapW*BitmapH*4）
    public int BitmapW, BitmapH;                   // 瓦片尺寸（=缓冲尺寸；缓存键/显示几何用）
    public Microsoft.Graphics.Canvas.CanvasBitmap? Gpu;
    public int GpuBytes;                                  // 该 GPU 副本的字节数（诊断记账用；UMA 上即系统内存占用）
    public bool OutOfDate;
    public int Refs = 1;
    public int CacheIdx = -1;

    /// <summary>条目是否还有可画的像素（native 缓冲 或 GPU 副本）。 GPU 副本建好后会释放 native 侧（见 ReleaseCpuBitmap），故不能只看 Pixels。</summary>
    public bool HasBitmap => Pixels != IntPtr.Zero || Gpu != null;

    /// <summary>FreePixmap 对应物：释放 native 瓦片缓冲。幂等（置零后重复调用无害）。 ⚠ 必须把 PixelsLen 一并置零 —— 否则「已释放」的瓦片会被误判为仍持有 native 缓冲。</summary>
    public void FreeCpuPixels(ITileRenderHost host)
    {
        var p = Pixels;
        if (p == IntPtr.Zero) return;
        int len = PixelsLen;
        Pixels = IntPtr.Zero;
        PixelsLen = 0;
        host.FreeTilePixels(p, len);
    }

    /// <summary>【外壳扩展】GPU 副本就位后丢弃 native 瓦片缓冲。 Sumatra 是 GDI 直 blit CPU pixmap，所以它必须留着 Pixmap；</summary>
    public void ReleaseCpuBitmap(ITileRenderHost host)
    {
        if (Gpu != null) FreeCpuPixels(host);
    }
}

internal sealed class PageRenderRequest
{
    public object Dm = null!;
    public int PageNo;
    public int Rotation;
    public float Zoom;
    public TilePosition Tile;           // 批量请求时取首颗瓦片（仅作标识/回退），实际集合见 BatchTiles
    public TilePosition[]? BatchTiles;  // 非空 = 同页同 zoom 的可见目标瓦片合并渲染（X0..Y1 为并集矩形）

    public int DevW, DevH, X0, Y0, X1, Y1;

    public bool Abort;
    public ulong Timestamp;
    public int ErrorCode;

    /// <summary>FitzAbortCookie 对应物（GlanceRXCookie 24B 共享块）。入队时 Zero（= Sumatra newRequest-&gt;abortCookie = nullptr）；</summary>
    public IntPtr Cookie;

    public int PredictiveOriginPageNo;
    public int NPredictiveRequests;
    public int[] PredictiveRequests = new int[TileRenderCache.KMaxPredictiveRequests];

    public Action<PageRenderRequest>? FinishedCb;
}

/// <summary>DisplayModel 的渲染侧对应物（GpuPageView 实现）。 ⚠ 单位铁律：本接口的矩形/尺寸一律【物理像素】，与 Sumatra 的 RenderCache 完全同单位 （Sumatra 的 pageOnScreen / viewPort / tile 矩形全是物…</summary>
internal interface ITileRenderHost
{
    int PageCount { get; }
    float PageWidthPt(int pageNo);
    float PageHeightPt(int pageNo);
    /// <summary>dm->GetZoomReal()：每 PDF 点的物理像素数（= z×96/72×DpiScale）。</summary>
    float ZoomReal(int pageNo);
    Size ViewPortSize { get; }
    Rect PageOnScreen(int pageNo);
    bool PageVisible(int pageNo);
    bool PageVisibleNearby(int pageNo);
    /// <summary>外壳呈现层旋转角（0/90/180/270）。出图与全部 tile 几何恒在【未旋转页帧】， 外壳负责把这份几何绕页中心转 rot 度画到屏幕上；</summary>
    int Rotation { get; }
    bool PauseRendering { get; }
    /// <summary>DisplayModel::RenderFinished → Repaint（已在 UI 线程）。</summary>
    void Repaint();
    void PostToUi(Action action);
    /// render thread 的渲染入口（= Sumatra `engine->RenderPage(RenderPageArgs)`）。
    (IntPtr Data, int Length, int W, int H) RenderTile(
        IntPtr cookie, int pageNo, int devW, int devH, int x0, int y0, int x1, int y1);

    void FreeTilePixels(IntPtr data, int length);

    /// <summary>BlitPixmapRegion 对应物（仅 UI 线程 Draw 帧内调用）。 target = 视口物理像素矩形；source = 位图内像素矩形（源索引必须用位图像素， 不能是 DIP —— 这是 Win2D DrawImage 的源/目标异单位陷阱）。</summary>
    void DrawTileBitmap(BitmapCacheEntry entry, Rect target, Rect source);

    /// <summary>仅把 CPU 位图上传为 GPU 副本（仅 UI 线程）。冻结预览保持期间对已就绪瓦片分帧预上传，避免切换帧集中拷贝卡顿。</summary>
    void PrepareTileBitmap(BitmapCacheEntry entry);
}

internal sealed class TileRenderCache : IDisposable
{
    public const int KMaxPageRequests = 8;
    public const int KMaxBitmapsCached = 128;

    public const int KMaxRenderThreads = 32;
    public const int KMaxPredictiveRequests = 4;
    private const int KInvalidZoom = -1;

    private const bool GConserveMemory = true;
    private const int GMaxRenderThreads = 8;

    private readonly object _cacheAccess = new();
    private readonly object _requestAccess = new();

    private readonly BitmapCacheEntry?[] _cache = new BitmapCacheEntry?[KMaxBitmapsCached];
    private int _cacheCount;
    private readonly PageRenderRequest[] _requests = new PageRenderRequest[KMaxPageRequests];
    private int _requestCount;

    private readonly ITileRenderHost _host;

    // RenderCache 构造：maxTileSize = {SM_CXSCREEN, SM_CYSCREEN}（÷DpiScale → DIP）。
    public Size MaxTileSize;
    public int NTileSizeReductions;

    // 渲染线程（惰性生成）：startRendering 信号量 + shouldExit。
    private readonly SemaphoreSlim _startRendering = new(0, int.MaxValue);
    private volatile bool _shouldExit;
    private readonly Thread?[] _renderThreads = new Thread?[KMaxRenderThreads];
    private readonly PageRenderRequest?[] _curReqs = new PageRenderRequest?[KMaxRenderThreads];
    private int _nRenderThreads;
    private int _maxRenderThreads;
    private int _idleThreads;

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;

    public TileRenderCache(ITileRenderHost host, Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        _host = host;
        _dispatcher = dispatcher;
        MaxTileSize = new Size(Win32Metrics.ScreenWidth, Win32Metrics.ScreenHeight);

        int numCores = Environment.ProcessorCount;
        _maxRenderThreads = Math.Max(GMaxRenderThreads, numCores);
        _maxRenderThreads = Math.Min(_maxRenderThreads, KMaxRenderThreads);
    }

    private static class Win32Metrics
    {
        public static readonly int ScreenWidth = GetSystemMetrics(0);
        public static readonly int ScreenHeight = GetSystemMetrics(1);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
    }

    /// <summary>缓存 zoom 键等价：允许 ±2 ulp 差。ScrollViewer.ZoomFactor 的 float 回读与提交值可差 1 ulp，
    /// 该差下设备页/瓦片取整相同、位图几何一致，不应被当成未命中（否则目标瓦片白渲染一轮）。</summary>
    private static bool ZoomKeyMatches(float a, float b)
    {
        if (a == b) return true;
        if (a <= 0f || b <= 0f) return false;
        int ia = BitConverter.SingleToInt32Bits(a);
        int ib = BitConverter.SingleToInt32Bits(b);
        int d = ia > ib ? ia - ib : ib - ia;
        return d <= 2;
    }

    private BitmapCacheEntry? FindLocked(object dm, int pageNo, int rotation, float zoom, TilePosition? tile)
    {
        rotation = NormalizeRotation(rotation);
        for (int i = 0; i < _cacheCount; i++)
        {
            var e = _cache[i]!;
            if (dm == e.Dm && pageNo == e.PageNo && rotation == e.Rotation &&
                (KInvalidZoom == zoom || ZoomKeyMatches(zoom, e.Zoom)) &&
                (tile is null || e.Tile.Equals(tile.Value)))
            {
                e.Refs++;
                return e;
            }
        }
        return null;
    }

    public bool Exists(object dm, int pageNo, int rotation, float zoom, TilePosition? tile)
    {
        lock (_cacheAccess)
        {
            var entry = FindLocked(dm, pageNo, rotation, zoom, tile);
            if (entry != null) DropCacheEntryLocked(entry);
            return entry != null;
        }
    }

    /// <summary>RenderCache::DropCacheEntry（refs 归零才真删；swap-remove 保持 cacheIdx 一致）。</summary>
    private bool DropCacheEntryLocked(BitmapCacheEntry entry)
    {
        int idx = entry.CacheIdx;
        if (idx < 0 || idx >= _cacheCount) return false;
        entry.Refs--;
        if (entry.Refs > 0) return false;

        ReleaseEntryPayload(entry);

        _cache[idx] = null;
        int lastIdx = _cacheCount - 1;
        if (lastIdx >= 0 && idx != lastIdx)
        {
            var moved = _cache[lastIdx]!;
            moved.CacheIdx = idx;
            _cache[idx] = moved;
            _cache[lastIdx] = null;
        }
        _cacheCount--;
        return true;
    }

    private bool DropCacheEntryIfNotUsedLocked(BitmapCacheEntry entry)
    {
        if (entry.Refs > 1) return false;
        return DropCacheEntryLocked(entry);
    }

    /// <summary>GPU 位图释放必须回 UI 线程（Draw 帧可能仍引用）。 诊断记账放在真正 Dispose() 之后 —— 这一列的意义就是量"已 Drop、还在等 Dispose"的纹理。</summary>
    private void DisposeGpuLocked(BitmapCacheEntry entry)
    {
        var gpu = entry.Gpu;
        int bytes = entry.GpuBytes;
        entry.Gpu = null;
        entry.GpuBytes = 0;
        if (gpu != null)
            _host.PostToUi(() =>
            {
                try { gpu.Dispose(); } catch { }
            });
    }

    /// <summary>条目彻底作废时释放两侧像素：GPU 副本 + native 瓦片缓冲（= FreePixmap）。 ⚠ 与 的区别：它【只】释放 GPU 侧，用于设备重建 （那时 native 侧要留下当回退，不能一起丢）。</summary>
    private void ReleaseEntryPayload(BitmapCacheEntry entry)
    {
        DisposeGpuLocked(entry);
        entry.FreeCpuPixels(_host);
    }

    /// <summary>外壳扩展：设备重建时作废全部 GPU 位图。仍持 CPU 真身的条目与 Sumatra 一致地保留； 已被 ReleaseCpuBitmap 掏空的条目此时已无像素可画 → 淘汰（否则会留下"有键无图"的空条目）。</summary>
    public void DropGpuResources()
    {
        lock (_cacheAccess)
        {
            for (int i = _cacheCount - 1; i >= 0; i--)
            {
                var e = _cache[i]!;
                DisposeGpuLocked(e);
                if (e.Pixels == IntPtr.Zero) DropCacheEntryLocked(e);
            }
        }
    }

    /// <summary>RenderCache.cpp FreeIfFull：缓存满时先淘汰同 dm 的不可见页瓦片，再淘汰其他 dm。</summary>
    private bool FreeIfFullLocked(PageRenderRequest req)
    {
        int n = _cacheCount;
        if (n < KMaxBitmapsCached) return true;

        object dm = req.Dm;
        for (int i = 0; i < n; i++)
        {
            var entry = _cache[i]!;
            if (entry.Dm == dm && !_host.PageVisibleNearby(entry.PageNo))
            {
                if (DropCacheEntryIfNotUsedLocked(entry)) return true;
            }
        }
        for (int i = 0; i < n; i++)
        {
            var entry = _cache[i]!;
            if (entry.Dm == dm) continue;
            if (DropCacheEntryIfNotUsedLocked(entry)) return true;
        }
        return false;
    }

    /// <summary>RenderCache::Add：先 FreePage 同瓦片（不同 zoom/rotation），再腾坑，再入缓存。 返回 true = 缓存已接管 native 缓冲所有权；false = 腾不出坑，调用方须自行 FreeTilePixels。</summary>
    private bool AddLocked(PageRenderRequest req, IntPtr pixels, int len, int w, int h)
        => AddEntryLocked(req, req.Tile, pixels, len, w, h);

    /// <summary>单颗瓦片入缓存（单瓦片/批量切块共用）：调用方交出的 pixels 在返回 true 时归缓存所有。w/h 是瓦片尺寸。</summary>
    private bool AddEntryLocked(PageRenderRequest req, TilePosition tile, IntPtr pixels, int len, int w, int h)
    {
        req.Rotation = NormalizeRotation(req.Rotation);

        // 同一瓦片可能已有不同 zoom/rotation 的旧图 → 先释放。
        FreePageLocked(req.Dm, req.PageNo, tile);

        bool hasSpace = FreeIfFullLocked(req);
        if (!hasSpace || _cacheCount >= KMaxBitmapsCached)
        {
            return false;   // 腾不出坑：丢弃本图（Sumatra 同路径 → 调用方 FreePixmap）。
        }

        var entry = new BitmapCacheEntry
        {
            Dm = req.Dm,
            PageNo = req.PageNo,
            Rotation = req.Rotation,
            Zoom = req.Zoom,
            Tile = tile,
            Pixels = pixels,
            PixelsLen = len,
            BitmapW = w,
            BitmapH = h,
            CacheIdx = _cacheCount
        };
        _cache[_cacheCount] = entry;
        _cacheCount++;
        return true;
    }

    /// <summary>GetTileRect：mediabox(pt) 内的瓦片矩形；row 以 PDF y-up 语义（源码原样翻转）。</summary>
    private static void GetTileRectPt(double mbX, double mbY, double mbW, double mbH, TilePosition tile,
        out double x, out double y, out double w, out double h)
    {
        double div = 1UL << tile.Res;
        w = mbW / div;
        h = mbH / div;
        x = mbX + tile.Col * w;
        y = mbY + ((div - tile.Row - 1) * h);
    }

    /// <summary>GetTileRectDevice 对应物（RenderCache.cpp:314）：瓦片设备像素矩形。 zoom 已是「每 PDF 点物理像素数」，</summary>
    private void GetTileRectDevice(int pageNo, float zoom, TilePosition tile,
        out int devW, out int devH, out int x0, out int y0, out int x1, out int y1)
    {
        double ptW = _host.PageWidthPt(pageNo), ptH = _host.PageHeightPt(pageNo);
        double dens = zoom;   // px/point
        devW = Math.Max(1, (int)Math.Round(ptW * dens));
        devH = Math.Max(1, (int)Math.Round(ptH * dens));
        if (tile.Res == 0 || tile.Res == TilePosition.InvalidRes)
        {
            x0 = 0; y0 = 0; x1 = devW; y1 = devH;
        }
        else
        {
            GetTileRectPt(0, 0, ptW, ptH, tile, out double tx, out double ty, out double tw, out double th);
            x0 = (int)Math.Round(tx * dens);
            y0 = (int)Math.Round(ty * dens);
            x1 = (int)Math.Round((tx + tw) * dens);
            y1 = (int)Math.Round((ty + th) * dens);
            x0 = Math.Clamp(x0, 0, devW); x1 = Math.Clamp(x1, 0, devW);
            y0 = Math.Clamp(y0, 0, devH); y1 = Math.Clamp(y1, 0, devH);
        }
    }

    /// GetTileOnScreen（RenderCache.cpp:328）1:1：tileOnScreen = 瓦片设备矩形 + pageOnScreen。
    /// ⚠ 这条整数对齐必须保住：一旦 tileOnScreen 带小数，factor 就变成 0.9998 之类，
    /// 每次上屏都会被 Linear 重采样一次 → 目标分辨率明明够了画面仍然发糊（实测症状）。
    private Rect GetTileOnScreen(int pageNo, float zoom, TilePosition tile, Rect pageOnScreen)
    {
        GetTileRectDevice(pageNo, zoom, tile, out _, out _, out int dx0, out int dy0, out int dx1, out int dy1);
        return new Rect(dx0 + pageOnScreen.X, dy0 + pageOnScreen.Y,
            Math.Max(0, dx1 - dx0), Math.Max(0, dy1 - dy0));
    }

    /// 视口在【未旋转页帧】里的最小外接矩形（物理像素）。
    /// ⚠ 它的原点不是 (0,0)，rot!=0 时可能落在页面中部 —— 只能当可见性判据，
    /// 不能无条件当绘制裁剪区（Sumatra 的 bounds 是屏幕脏矩形，两者不是一回事）。
    private Rect PageFrameViewPort(Rect pageOnScreen)
    {
        int rot = _host.Rotation % 360;
        var vp = _host.ViewPortSize;
        double vw = vp.Width, vh = vp.Height;
        if (rot == 0 || vw <= 0 || vh <= 0) return new Rect(0, 0, vw, vh);

        double cx = pageOnScreen.X + pageOnScreen.Width / 2.0;
        double cy = pageOnScreen.Y + pageOnScreen.Height / 2.0;
        double rad = -rot * Math.PI / 180.0;
        double cs = Math.Cos(rad), sn = Math.Sin(rad);
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        void Accum(double x, double y)
        {
            double ox = x - cx, oy = y - cy;
            double rx = cx + ox * cs - oy * sn;
            double ry = cy + ox * sn + oy * cs;
            if (rx < minX) minX = rx;
            if (rx > maxX) maxX = rx;
            if (ry < minY) minY = ry;
            if (ry > maxY) maxY = ry;
        }
        Accum(0, 0); Accum(vw, 0); Accum(vw, vh); Accum(0, vh);
        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>IsTileVisible（fuzz 语义原样：0.5/2.0 扩边）。</summary>
    private bool IsTileVisible(int pageNo, TilePosition tile, double fuzz)
    {
        float zoom = _host.ZoomReal(pageNo);
        Rect r = _host.PageOnScreen(pageNo);
        if (r.IsEmpty) return false;
        // Sumatra 的 pi->pageOnScreen 恒为整数 Rect；取整后与 Paint / 外壳旋转枢轴同帧同值。
        r = new Rect(Math.Round(r.X), Math.Round(r.Y), Math.Round(r.Width), Math.Round(r.Height));
        Rect tileOnScreen = GetTileOnScreen(pageNo, zoom, tile, r);
        double dx = tileOnScreen.Width * fuzz * 0.5;
        double dy = tileOnScreen.Height * fuzz * 0.5;
        tileOnScreen = new Rect(tileOnScreen.X - dx, tileOnScreen.Y - dy,
            tileOnScreen.Width * (fuzz + 1), tileOnScreen.Height * (fuzz + 1));
        tileOnScreen.Intersect(PageFrameViewPort(r));
        return !tileOnScreen.IsEmpty;
    }

    /// <summary>RenderCache::FreePage：释放某页全部瓦片，或按 tile 语义（row=-1 → 其他分辨率）。</summary>
    private void FreePageLocked(object dm, int pageNo, TilePosition tile)
    {
        for (int i = _cacheCount - 1; i >= 0; i--)
        {
            var entry = _cache[i]!;
            bool shouldFree = entry.Dm == dm && entry.PageNo == pageNo;
            if (shouldFree)
            {
                shouldFree = entry.Tile.Equals(tile) ||
                             tile.Row == ushort.MaxValue && entry.Tile.Res > 0 && entry.Tile.Res != tile.Res ||
                             tile.Row == ushort.MaxValue && entry.Tile.Res == 0 && entry.OutOfDate;
            }
            if (shouldFree) DropCacheEntryIfNotUsedLocked(entry);
        }
    }

    private void FreeForDisplayModelLocked(object dm)
    {
        for (int i = _cacheCount - 1; i >= 0; i--)
        {
            var entry = _cache[i]!;
            if (entry.Dm == dm) DropCacheEntryIfNotUsedLocked(entry);
        }
    }

    public void FreeForDisplayModel(object dm)
    {
        lock (_cacheAccess) FreeForDisplayModelLocked(dm);
    }

    /// RenderCache::KeepForDisplayModel（RenderCache.cpp:415）1:1：重载文档时保留可见页的 缓存位图以免闪烁，
    /// 重新渲染。⚠ Glance 目前是「换文档即 ShutdownRenderCache + CreateRenderCache」，
    public void KeepForDisplayModel(object oldDm, object newDm)
    {
        lock (_cacheAccess)
        {
            for (int i = 0; i < _cacheCount; i++)
            {
                var entry = _cache[i]!;
                if (entry.Dm != oldDm) continue;
                if (_host.PageVisible(entry.PageNo)) entry.Dm = newDm;
                entry.Zoom = KInvalidZoom;
                entry.OutOfDate = true;
            }
        }
    }

    public void FreeNotVisible()
    {
        lock (_cacheAccess)
        {
            for (int i = _cacheCount - 1; i >= 0; i--)
            {
                var entry = _cache[i]!;
                bool shouldFree = !_host.PageVisibleNearby(entry.PageNo);
                if (!shouldFree && entry.Tile.Res > 1)
                    shouldFree = !IsTileVisible(entry.PageNo, entry.Tile, 2.0);
                if (shouldFree) DropCacheEntryIfNotUsedLocked(entry);
            }
        }
    }

    /// RenderCache::GetTileRes 1:1：factorAvg = sqrt(fw×fh)（pixelbox/maxTileSize 几何均值），
    /// ⚠ 本函数【不得】依赖旋转角。Sumatra 比的是旋转后的 pixelbox 与 viewport，那是因为它的
    /// 未旋转页帧，必须用未旋转 pixelbox 比未旋转 viewport。一旦让 res 随角度变化，转到一个
    public ushort GetTileRes(int pageNo, float? zoom = null)
    {
        double ptW = _host.PageWidthPt(pageNo), ptH = _host.PageHeightPt(pageNo);
        float zv = zoom ?? _host.ZoomReal(pageNo);
        var viewPort = _host.ViewPortSize;

        double pixelW = ptW * zv, pixelH = ptH * zv;   // 物理像素（与 maxTileSize 同单位）

        double factorW = pixelW / (MaxTileSize.Width + 1);
        double factorH = pixelH / (MaxTileSize.Height + 1);
        double factorAvg = Math.Sqrt(factorW * factorH);

        if (pixelW <= viewPort.Width || pixelH < viewPort.Height)
            factorAvg /= 2.0;

        ushort res = 0;
        if (factorAvg > 1.5)
            res = (ushort)Math.Ceiling(Math.Log(factorAvg) / Math.Log(2.0));
        return Math.Min(res, (ushort)30);
    }

    public ushort GetMaxTileRes(int pageNo, int rotation)
    {
        lock (_cacheAccess)
        {
            ushort maxRes = 0;
            for (int i = 0; i < _cacheCount; i++)
            {
                var e = _cache[i]!;
                if (e.Dm == _host && e.PageNo == pageNo && e.Rotation == NormalizeRotation(rotation))
                    maxRes = Math.Max(e.Tile.Res, maxRes);
            }
            return maxRes;
        }
    }

    /// <summary>RenderCache::ReduceTileSize：maxTileSize 减半并清空全部缓存/请求（内存压力兜底）。</summary>
    public bool ReduceTileSize()
    {
        if (MaxTileSize.Width < 200 || MaxTileSize.Height < 200) return false;

        lock (_requestAccess)
        {
            lock (_cacheAccess)
            {
                if (MaxTileSize.Width > MaxTileSize.Height)
                    MaxTileSize = new Size(MaxTileSize.Width / 2, MaxTileSize.Height);
                else
                    MaxTileSize = new Size(MaxTileSize.Width, MaxTileSize.Height / 2);
                NTileSizeReductions++;

                for (int i = _cacheCount - 1; i >= 0; i--) ReleaseEntryPayload(_cache[i]!);
                Array.Clear(_cache);
                _cacheCount = 0;
                _requestCount = 0;
                for (int i = 0; i < _nRenderThreads; i++) AbortCurrentRequestLocked(i);
            }
        }
        return true;
    }

    /// <summary>请求是否覆盖给定瓦片：批量请求看 BatchTiles，单瓦片请求看 Tile。</summary>
    private static bool RequestCoversTile(PageRenderRequest req, object dm, int pageNo, TilePosition tile)
    {
        if (req.Dm != dm || req.PageNo != pageNo) return false;
        var bt = req.BatchTiles;
        if (bt == null) return req.Tile.Equals(tile);
        for (int i = 0; i < bt.Length; i++)
            if (bt[i].Equals(tile)) return true;
        return false;
    }

    /// <summary>该瓦片是否已有同页同 zoom 的在途或排队请求覆盖（批量/单瓦片均可）。调用方须持 _requestAccess。</summary>
    private bool PendingCoversTileLocked(object dm, int pageNo, float zoom, TilePosition tile)
    {
        for (int i = 0; i < _nRenderThreads; i++)
        {
            var cr = _curReqs[i];
            if (cr != null && !cr.Abort && ZoomKeyMatches(cr.Zoom, zoom) && RequestCoversTile(cr, dm, pageNo, tile))
                return true;
        }
        for (int i = 0; i < _requestCount; i++)
        {
            var r = _requests[i]!;
            if (ZoomKeyMatches(r.Zoom, zoom) && RequestCoversTile(r, dm, pageNo, tile))
                return true;
        }
        return false;
    }

    /// <summary>RenderCache::RequestRendering(dm,pageNo)：res≤1 才整页请求（res==1 连带第一行第二块）。</summary>
    public void RequestRendering(object dm, int pageNo)
    {
        if (_host.ZoomReal(pageNo) <= 0) return;
        var tile = new TilePosition(GetTileRes(pageNo), 0, 0);
        if (tile.Res > 1) return;

        RequestRendering(dm, pageNo, tile);
        if (tile.Res == 1 && !IsRenderQueueFull)
        {
            tile = new TilePosition(tile.Res, 0, 1);
            RequestRendering(dm, pageNo, tile, clearQueueForPage: false);
        }
    }

    public void RequestRendering(object dm, int pageNo, TilePosition tile, bool clearQueueForPage = true,
        int[]? predictivePages = null, int predictiveOriginPageNo = 0)
    {
        if (_host.PauseRendering) return;

        lock (_requestAccess)
        {
            for (int i = 0; i < _nRenderThreads; i++)
            {
                var cr = _curReqs[i];
                if (cr != null && cr.Dm == dm && !_host.PageVisibleNearby(cr.PageNo))
                    AbortCurrentRequestLocked(i);
            }

            // Sumatra 在这里用 dm->GetRotation()（它的位图已烘入 rotation，必须分键）。
            int rotation = NormalizeRotation(0);
            float zoom = _host.ZoomReal(pageNo);

            for (int i = 0; i < _nRenderThreads; i++)
            {
                var cr = _curReqs[i];
                if (cr != null && !cr.Abort && RequestCoversTile(cr, dm, pageNo, tile))
                {
                    if (ZoomKeyMatches(cr.Zoom, zoom) && cr.Rotation == rotation)
                        return;
                    AbortCurrentRequestLocked(i);
                }
            }

            if (clearQueueForPage)
                ClearQueueForDisplayModelLocked(dm, pageNo, tile);

            for (int i = 0; i < _requestCount; i++)
            {
                var req = _requests[i]!;
                if (RequestCoversTile(req, dm, pageNo, tile))
                {
                    if (ZoomKeyMatches(req.Zoom, zoom) && req.Rotation == rotation)
                    {
                        var tmp = _requests[_requestCount - 1]!;
                        _requests[_requestCount - 1] = req;
                        _requests[i] = tmp;
                        return;
                    }
                    if (req.BatchTiles == null)
                    {
                        // 同瓦片不同 zoom → 原位改参（Sumatra 原样）。
                        // ⚠ Sumatra 的 req 只存 zoom/rotation，设备几何在渲染线程里按 zoom
                        //   故必须与 Render() 入队路径做同一套几何重算。
                        req.Zoom = zoom;
                        req.Rotation = rotation;
                        GetTileRectDevice(pageNo, zoom, tile,
                            out int devW2, out int devH2, out int x02, out int y02, out int x12, out int y12);
                        req.DevW = devW2; req.DevH = devH2;
                        req.X0 = x02; req.Y0 = y02; req.X1 = x12; req.Y1 = y12;
                        return;
                    }
                }
            }

            if (Exists(dm, pageNo, rotation, zoom, tile))
            {
                return;
            }

            Render(dm, pageNo, rotation, zoom, tile, predictivePages, predictiveOriginPageNo);
        }
    }

    /// <summary>【整页低清底图】确保该页有一张整页低清图垫底（替身缩放时填缝）。
    /// 走正常出图队列（RequestBatchRendering）+ 正常在途去重，与瓦片出图同一时机、同一机制，无特例。
    /// 低 zoom = 整页装进视口；专用 tile 键 Col=MaxValue 与主 res0 隔离，避免同页同键互相顶掉。
    /// 页滚出可见范围后由 FreeNotVisible 回收。</summary>
    public void EnsureFallbackBase(int pageNo)
    {
        if (_host.PauseRendering) return;
        var tile = new TilePosition(0, 0, ushort.MaxValue);   // 保底专用键

        // 缓存命中检查（纯查询，不增 Refs）
        lock (_cacheAccess)
        {
            for (int i = 0; i < _cacheCount; i++)
            {
                var e = _cache[i]!;
                if (e.Dm == _host && e.PageNo == pageNo && e.Tile.Equals(tile) && e.HasBitmap)
                    return;
            }
        }

        double ptW = _host.PageWidthPt(pageNo), ptH = _host.PageHeightPt(pageNo);
        var vp = _host.ViewPortSize;
        if (ptW <= 0 || ptH <= 0 || vp.Width <= 0 || vp.Height <= 0) return;
        float baseZoom = (float)(Math.Min(vp.Width / ptW, vp.Height / ptH) * 0.95);
        if (baseZoom <= 0) return;

        // 正常在途去重：与主瓦片出图同一套 PendingCoversTileLocked
        lock (_requestAccess)
        {
            if (PendingCoversTileLocked(_host, pageNo, baseZoom, tile)) return;
        }

        // 走正常批量队列：整页矩形一次渲染，worker 切块入缓存（与瓦片出图完全同一路径）
        int devW = Math.Max(1, (int)Math.Round(ptW * baseZoom));
        int devH = Math.Max(1, (int)Math.Round(ptH * baseZoom));
        RequestBatchRendering(_host, pageNo, baseZoom, new[] { tile }, devW, devH, 0, 0, devW, devH);
    }

    /// <summary>可见目标瓦片拉取（缩放 hold 的预取/落定、平移与滚轮滚动）：把视口内缺图的 targetRes 瓦片
    /// 合并成一次 union 渲染（批量）。在途/排队请求已覆盖的瓦片逐颗剔除，新露出的缺图可继续追加批次。返回是否已全部就绪。</summary>
    public bool RequestVisibleTargetTiles(object dm, int pageNo, Rect pageOnScreen, float zoom)
    {
        if (_host.PauseRendering) return false;
        // 高倍率可见页才需要整页低清底图垫缝；低倍率主路径的 (0,0,0) 本身就是整页图，无需重复渲。
        // 相邻页预取不受此限——低倍率下正需要提前备好相邻页的整页图，减少滚动空白。
        if (GetTileRes(pageNo, zoom) > 0) EnsureFallbackBase(pageNo);
        var tiles = new System.Collections.Generic.List<TilePosition>();
        CollectVisibleTargetTiles(pageNo, pageOnScreen, zoom, tiles);

        var missing = new System.Collections.Generic.List<TilePosition>();
        foreach (var t in tiles)
        {
            bool ok;
            lock (_cacheAccess)
            {
                var e = FindLocked(_host, pageNo, 0, zoom, t);
                ok = e != null && e.HasBitmap;
                if (e != null) DropCacheEntryLocked(e);
            }
            if (!ok) missing.Add(t);
        }
        if (missing.Count == 0) return true;

        // 逐颗剔除已有在途/排队请求（批量或单瓦片）覆盖的瓦片，只对真正无人管的缺图组批。
        lock (_requestAccess)
        {
            int w = 0;
            for (int i = 0; i < missing.Count; i++)
            {
                if (PendingCoversTileLocked(dm, pageNo, zoom, missing[i])) continue;
                if (w != i) missing[w] = missing[i];
                w++;
            }
            if (w < missing.Count) missing.RemoveRange(w, missing.Count - w);
        }
        if (missing.Count == 0) return false;

        if (missing.Count == 1)
        {
            // 单瓦片直出：union 矩形即该瓦片矩形，切块只会整片 memcpy 一遍。
            // native 缓冲直接 AddLocked 入缓存，零额外拷贝；多瓦片才走合批 union 省 (N-1) 次 dl.run。
            RequestRendering(dm, pageNo, missing[0], clearQueueForPage: false);
            return false;
        }

        GetTileRectDevice(pageNo, zoom, missing[0],
            out int devW, out int devH, out int ux0, out int uy0, out int ux1, out int uy1);
        for (int i = 1; i < missing.Count; i++)
        {
            GetTileRectDevice(pageNo, zoom, missing[i],
                out _, out _, out int tx0, out int ty0, out int tx1, out int ty1);
            if (tx0 < ux0) ux0 = tx0;
            if (ty0 < uy0) uy0 = ty0;
            if (tx1 > ux1) ux1 = tx1;
            if (ty1 > uy1) uy1 = ty1;
        }
        RequestBatchRendering(dm, pageNo, zoom, missing.ToArray(), devW, devH, ux0, uy0, ux1, uy1);
        return false;
    }

    /// <summary>批量请求入队（同页同 zoom 同 targetRes 的一组可见瓦片）：渲染并集矩形一次，worker 完成后按瓦片切块入缓存。</summary>
    private void RequestBatchRendering(object dm, int pageNo, float zoom, TilePosition[] tiles,
        int devW, int devH, int x0, int y0, int x1, int y1)
    {
        if (_host.PauseRendering) return;
        lock (_requestAccess)
        {
            for (int i = 0; i < _nRenderThreads; i++)
            {
                var cr = _curReqs[i];
                if (cr != null && cr.Dm == dm && !_host.PageVisibleNearby(cr.PageNo))
                    AbortCurrentRequestLocked(i);
            }

            PageRenderRequest newRequest;
            if (_requestCount == KMaxPageRequests)
            {
                var oldest = _requests[0]!;
                if (oldest.FinishedCb != null)
                {
                    oldest.Abort = true;
                    oldest.ErrorCode = 0;
                    oldest.FinishedCb.Invoke(oldest);
                }
                for (int i = 0; i < KMaxPageRequests - 1; i++)
                    _requests[i] = _requests[i + 1];
                newRequest = new PageRenderRequest();
                _requests[KMaxPageRequests - 1] = newRequest;
            }
            else
            {
                newRequest = new PageRenderRequest();
                _requests[_requestCount] = newRequest;
                _requestCount++;
            }

            newRequest.Dm = dm;
            newRequest.PageNo = pageNo;
            newRequest.Rotation = NormalizeRotation(0);
            newRequest.Zoom = zoom;
            newRequest.Tile = tiles[0];
            newRequest.BatchTiles = tiles;
            newRequest.DevW = devW;
            newRequest.DevH = devH;
            newRequest.X0 = x0;
            newRequest.Y0 = y0;
            newRequest.X1 = x1;
            newRequest.Y1 = y1;
            newRequest.Abort = false;
            newRequest.Timestamp = (ulong)Environment.TickCount64;
            newRequest.ErrorCode = 0;
            newRequest.PredictiveOriginPageNo = 0;
            newRequest.NPredictiveRequests = 0;
            newRequest.FinishedCb = OnRenderFinished;
            _startRendering.Release();

            if (_idleThreads == 0 && _nRenderThreads < _maxRenderThreads)
            {
                int idx = _nRenderThreads;
                var t = new Thread(RenderCacheThread)
                {
                    IsBackground = true,
                    Name = "RenderCacheThread",
                    Priority = ThreadPriority.BelowNormal
                };
                _renderThreads[idx] = t;
                t.Start(idx);
                _nRenderThreads++;
            }
        }
    }

    public void RequestPredictiveRendering(object dm, int originPageNo, int[] pages, int nPages)
    {
        if (_host.PauseRendering) return;
        if (!_host.PageVisible(originPageNo)) return;

        int rotation = 0;
        int i = 0;
        for (; i < nPages; i++)
        {
            int pageNo = pages[i];
            if (pageNo < 0 || pageNo >= _host.PageCount) continue;
            float zoom = _host.ZoomReal(pageNo);
            if (zoom <= 0) continue;
            var tile = new TilePosition(GetTileRes(pageNo), 0, 0);
            if (tile.Res > 1) continue;
            if (!Exists(dm, pageNo, rotation, zoom, tile)) break;
        }
        if (i >= nPages) return;

        int[] chain = new int[KMaxPredictiveRequests];
        int nChain = 0;
        for (int j = i + 1; j < nPages; j++) chain[nChain++] = pages[j];
        var tile2 = new TilePosition(GetTileRes(pages[i]), 0, 0);
        RequestRendering(dm, pages[i], tile2, true, chain, originPageNo);
    }

    // ---------------- Render（690-774）：入队（LIFO，cap 8）+ 惰性线程 ----------------

    private bool Render(object dm, int pageNo, int rotation, float zoom, TilePosition tile,
        int[]? predictivePages, int predictiveOriginPageNo)
    {
        if (_host.PauseRendering) return false;

        lock (_requestAccess)
        {
            PageRenderRequest newRequest;
            if (_requestCount == KMaxPageRequests)
            {
                // 队满 → 弹最老请求（以 abort 语义通知其回调）。
                var oldest = _requests[0]!;
                if (oldest.FinishedCb != null)
                {
                    oldest.Abort = true;
                    oldest.ErrorCode = 0;
                    oldest.FinishedCb.Invoke(oldest);
                }
                for (int i = 0; i < KMaxPageRequests - 1; i++)
                    _requests[i] = _requests[i + 1];
                newRequest = new PageRenderRequest();
                _requests[KMaxPageRequests - 1] = newRequest;
            }
            else
            {
                newRequest = new PageRenderRequest();
                _requests[_requestCount] = newRequest;
                _requestCount++;
            }

            newRequest.Dm = dm;
            newRequest.PageNo = pageNo;
            newRequest.Rotation = rotation;
            newRequest.Zoom = zoom;
            newRequest.Tile = tile;
            GetTileRectDevice(pageNo, zoom, tile, out int devW, out int devH, out int x0, out int y0, out int x1, out int y1);
            newRequest.DevW = devW; newRequest.DevH = devH;
            newRequest.X0 = x0; newRequest.Y0 = y0; newRequest.X1 = x1; newRequest.Y1 = y1;
            newRequest.Abort = false;
            newRequest.Timestamp = (ulong)Environment.TickCount64;
            newRequest.ErrorCode = 0;
            newRequest.PredictiveOriginPageNo = predictiveOriginPageNo;
            newRequest.NPredictiveRequests = 0;
            if (predictivePages != null)
            {
                newRequest.NPredictiveRequests = Math.Min(predictivePages.Length, KMaxPredictiveRequests);
                for (int i = 0; i < newRequest.NPredictiveRequests; i++)
                    newRequest.PredictiveRequests[i] = predictivePages[i];
            }
            newRequest.FinishedCb = OnRenderFinished;

            _startRendering.Release();

            // 惰性线程生成（Render() 原样）：无空闲线程且未达上限 → 起新线程。
            if (_idleThreads == 0 && _nRenderThreads < _maxRenderThreads)
            {
                int idx = _nRenderThreads;
                var t = new Thread(RenderCacheThread)
                {
                    IsBackground = true,
                    Name = "RenderCacheThread",
                    Priority = ThreadPriority.BelowNormal
                };
                _renderThreads[idx] = t;
                t.Start(idx);
                _nRenderThreads++;
            }
            return true;
        }
    }

    /// <summary>DisplayModel::RenderFinishedAsync 对应物：回 UI 线程后由 shell 判定重绘/续链。</summary>
    private void OnRenderFinished(PageRenderRequest req)
    {
        if (req.Abort) return;
        _host.PostToUi(() => RenderFinishedOnUi(req));
    }

    private void RenderFinishedOnUi(PageRenderRequest req)
    {
        if (req.Abort) return;
        if (req.ErrorCode != 0)
        {
            _host.Repaint();
        }
        else if (_host.PageVisibleNearby(req.PageNo))
        {
            _host.Repaint();
        }
        // 继续预测链（失败也继续——一条坏页不打断后续预测，Sumatra 原样）。
        if (req.NPredictiveRequests > 0)
        {
            int[] pred = new int[req.NPredictiveRequests];
            Array.Copy(req.PredictiveRequests, pred, req.NPredictiveRequests);
            RequestPredictiveRendering(req.Dm, req.PredictiveOriginPageNo, pred, req.NPredictiveRequests);
        }
    }

    public int GetRenderDelay(object dm, int pageNo, TilePosition tile)
    {
        lock (_requestAccess)
        {
            ulong now = (ulong)Environment.TickCount64;
            for (int i = 0; i < _nRenderThreads; i++)
            {
                var cr = _curReqs[i];
                if (cr != null && !cr.Abort && RequestCoversTile(cr, dm, pageNo, tile))
                    return (int)(now - cr.Timestamp);
            }
            for (int i = 0; i < _requestCount; i++)
            {
                var req = _requests[i]!;
                if (RequestCoversTile(req, dm, pageNo, tile))
                    return (int)(now - req.Timestamp);
            }
            return TileRenderDelay.Undefined;
        }
    }

    private bool GetNextRequestLocked(PageRenderRequest req, int threadIdx)
    {
        if (_requestCount <= 0 || _requestCount > KMaxPageRequests) return false;
        int idx = _requestCount - 1;
        _requestCount = idx;
        // 浅拷贝字段（req 是线程栈上的复用对象）。
        var src = _requests[idx]!;
        req.Dm = src.Dm; req.PageNo = src.PageNo; req.Rotation = src.Rotation; req.Zoom = src.Zoom;
        req.Tile = src.Tile;
        req.BatchTiles = src.BatchTiles;
        src.BatchTiles = null;
        req.DevW = src.DevW; req.DevH = src.DevH;
        req.X0 = src.X0; req.Y0 = src.Y0; req.X1 = src.X1; req.Y1 = src.Y1;
        req.Abort = src.Abort;
        req.Timestamp = src.Timestamp;
        req.ErrorCode = 0;
        req.Cookie = IntPtr.Zero;   // 队列条目尚未开渲（= Sumatra newRequest->abortCookie = nullptr）
        req.PredictiveOriginPageNo = src.PredictiveOriginPageNo;
        req.NPredictiveRequests = src.NPredictiveRequests;
        Array.Copy(src.PredictiveRequests, req.PredictiveRequests, KMaxPredictiveRequests);
        req.FinishedCb = src.FinishedCb;
        _curReqs[threadIdx] = req;
        return true;
    }

    private bool ClearCurrentRequestLocked(int threadIdx)
    {
        _curReqs[threadIdx] = null;
        return _requestCount == 0;
    }

    public void CancelRenderingBlocking(object dm)
    {
        ClearQueueForDisplayModel(dm);
        for (;;)
        {
            bool found = false;
            lock (_requestAccess)
            {
                for (int i = 0; i < _nRenderThreads; i++)
                {
                    if (_curReqs[i] != null && _curReqs[i]!.Dm == dm)
                    {
                        AbortCurrentRequestLocked(i);
                        found = true;
                    }
                }
                if (!found) { ClearQueueForDisplayModelLocked(dm, null, null); return; }
            }
            Thread.Sleep(50);
        }
    }

    public bool IsRenderingFor(object dm)
    {
        lock (_requestAccess)
        {
            for (int i = 0; i < _nRenderThreads; i++)
                if (_curReqs[i] != null && _curReqs[i]!.Dm == dm) return true;
            return false;
        }
    }

    /// <summary>外壳扩展：渲染线程忙或队列非空（EnsureWorkerCacheFlush 判定用）。</summary>
    public bool IsBusy()
    {
        lock (_requestAccess)
        {
            if (_requestCount > 0) return true;
            for (int i = 0; i < _nRenderThreads; i++)
                if (_curReqs[i] != null) return true;
            return false;
        }
    }

    public void AbortRendering(object dm)
    {
        lock (_requestAccess)
        {
            ClearQueueForDisplayModelLocked(dm, null, null);
            for (int i = 0; i < _nRenderThreads; i++)
            {
                if (_curReqs[i] != null && _curReqs[i]!.Dm == dm)
                    AbortCurrentRequestLocked(i);
            }
        }
    }

    /// <summary>作废旧手势的目标批量预取（新手势/打断吞掉旧手势）：在途 Abort、排队移除；普通单瓦片请求不受影响。</summary>
    public void CancelBatchRendering(object dm)
    {
        lock (_requestAccess)
        {
            for (int i = 0; i < _nRenderThreads; i++)
            {
                var cr = _curReqs[i];
                if (cr != null && cr.Dm == dm && cr.BatchTiles != null)
                    AbortCurrentRequestLocked(i);
            }
            int w = 0;
            for (int i = 0; i < _requestCount; i++)
            {
                var r = _requests[i]!;
                if (r.Dm == dm && r.BatchTiles != null)
                {
                    r.Abort = true;
                    continue;
                }
                if (w != i) _requests[w] = r;
                w++;
            }
            _requestCount = w;
        }
    }

    private void ClearQueueForDisplayModelLocked(object? dm, int? pageNo, TilePosition? tile)
    {
        int reqCount = _requestCount;
        int curPos = 0;
        for (int i = 0; i < reqCount; i++)
        {
            var req = _requests[i]!;
            bool shouldRemove = (dm == null || req.Dm == dm) &&
                                (pageNo is null || req.PageNo == pageNo.Value) &&
                                (tile is null || req.Tile.Res != tile.Value.Res ||
                                 !IsTileVisible(req.PageNo, tile.Value, 0.5));
            if (i != curPos) _requests[curPos] = req;
            if (shouldRemove)
            {
                _requestCount--;
            }
            else curPos++;
        }
    }

    public void ClearQueueForDisplayModel(object dm)
    {
        lock (_requestAccess) ClearQueueForDisplayModelLocked(dm, null, null);
    }

    private void AbortCurrentRequestLocked(int threadIdx)
    {
        var cr = _curReqs[threadIdx];
        if (cr == null) return;
        // AbortCookie 对应物（Sumatra RenderCache.cpp:1043-1052）：置标志 +
        // 在途渲染毫秒级终止，而不是跑完全程再丢弃（400% 快滚 CPU 风暴根因）。
        cr.Abort = true;
        if (cr.Cookie != IntPtr.Zero)
        {
            try { GlanceRX.Interop.GlanceRXCookie.Abort(cr.Cookie); } catch { }
        }
    }

    /// <summary>批量渲染结果切块入缓存：从 union BGRA 按每颗瓦片设备矩形复制成独立 native 缓冲并 AddEntry。
    /// 任一颗切块/入缓存失败置 ErrorCode=1（仍继续其余瓦片，成功后缺的由下一轮请求补）。</summary>
    private void CommitBatchOnWorker(PageRenderRequest req, IntPtr unionPtr, int unionW, int unionH)
    {
        var tiles = req.BatchTiles!;
        bool anyFail = false;
        for (int i = 0; i < tiles.Length; i++)
        {
            TilePosition tile = tiles[i];
            GetTileRectDevice(req.PageNo, req.Zoom, tile, out _, out _, out int tx0, out int ty0, out int tx1, out int ty1);
            int tw = tx1 - tx0, th = ty1 - ty0;
            int rx = tx0 - req.X0, ry = ty0 - req.Y0;
            if (tw <= 0 || th <= 0 ||
                rx < 0 || ry < 0 || rx + tw > unionW || ry + th > unionH)
            {
                anyFail = true;
                continue;
            }
            int len = tw * th * 4;
            IntPtr dst = GlanceRX.Interop.GlanceRXNative.memory_alloc((ulong)len);
            if (dst == IntPtr.Zero) { anyFail = true; continue; }
            try
            {
                GlanceRX.Interop.GlanceRXNative.copy_bgra_rect(unionPtr, (uint)unionW, (uint)rx, (uint)ry, dst, (uint)tw, (uint)th);
            }
            catch
            {
                GlanceRX.Interop.GlanceRXNative.memory_free(dst, (ulong)len);
                anyFail = true;
                continue;
            }
            bool owned;
            lock (_cacheAccess) owned = AddEntryLocked(req, tile, dst, len, tw, th);
            if (!owned)
            {
                _host.FreeTilePixels(dst, len);
                anyFail = true;
            }
        }
        req.ErrorCode = anyFail ? 1 : 0;
    }

    private void RenderCacheThread(object? data)
    {
        int threadIdx = (int)data!;
        var req = new PageRenderRequest();
        IntPtr pendingCookie = IntPtr.Zero;   // 本线程当前在渲请求的 abort block（C# 所有）

        for (;;)
        {
            if (_shouldExit) break;
            bool queueEmpty;
            lock (_requestAccess)
            {
                // 清 _curReqs[threadIdx]（= Sumatra ClearCurrentRequest）。
                queueEmpty = ClearCurrentRequestLocked(threadIdx);
                if (pendingCookie != IntPtr.Zero)
                {
                    try { GlanceRX.Interop.GlanceRXCookie.Free(pendingCookie); } catch { }
                    pendingCookie = IntPtr.Zero;
                }
            }
            if (queueEmpty)
            {
                lock (_requestAccess) _idleThreads++;
                _startRendering.Wait();
                lock (_requestAccess) _idleThreads--;
                if (_shouldExit) break;
            }

            IntPtr cookie = IntPtr.Zero;
            lock (_requestAccess)
            {
                if (!GetNextRequestLocked(req, threadIdx)) { continue; }
                // FitzAbortCookie 分配（Sumatra: RenderPageArgs{&req.abortCookie} 由引擎
                try
                {
                    cookie = GlanceRX.Interop.GlanceRXCookie.New();
                    req.Cookie = cookie;
                    pendingCookie = cookie;
                }
                catch { cookie = IntPtr.Zero; req.Cookie = IntPtr.Zero; }
            }

            if (!_host.PageVisibleNearby(req.PageNo))
            {
                // Sumatra：无回调的 legacy 请求跳过不可见页；带回调的照样渲染
            }

            if (_host.PauseRendering) continue;

            // Sumatra render thread：同步调引擎拿 Pixmap*，没有 Task / 信号量 / 线程池跳转。
            IntPtr tilePtr = IntPtr.Zero;
            int len = 0, w = 0, h = 0;
            try
            {
                (tilePtr, len, w, h) = _host.RenderTile(
                    cookie, req.PageNo, req.DevW, req.DevH, req.X0, req.Y0, req.X1, req.Y1);
            }
            catch
            {
                tilePtr = IntPtr.Zero;
                req.ErrorCode = 1;
            }

            if (tilePtr == IntPtr.Zero || len <= 0)
            {
                req.ErrorCode = 1;
                req.FinishedCb?.Invoke(req);
                continue;
            }

            if (req.Abort)
            {
                _host.FreeTilePixels(tilePtr, len);   // 已打断 → 丢弃结果（AbortCookie 语义）
                req.FinishedCb?.Invoke(req);
                continue;
            }

            if (req.BatchTiles != null)
            {
                // 批量：union 渲染结果在 worker 内切成每颗瓦片独立缓冲入缓存；union 缓冲本身即释放。
                try { CommitBatchOnWorker(req, tilePtr, w, h); }
                catch { req.ErrorCode = 1; }
                _host.FreeTilePixels(tilePtr, len);
                req.FinishedCb?.Invoke(req);
                continue;
            }

            bool owned = false;
            try
            {
                // AddLocked 腾不出坑时返回 false（Sumatra 同路径），由下面 FreePixmap 兜底。
                lock (_cacheAccess) owned = AddLocked(req, tilePtr, len, w, h);
                req.ErrorCode = owned ? 0 : 1;
            }
            catch
            {
                req.ErrorCode = 1;
            }
            if (!owned) _host.FreeTilePixels(tilePtr, len);

            req.FinishedCb?.Invoke(req);
        }
    }

    /// <summary>RenderCache::PaintTile：画一颗瓦片；未命中按需请求。返回 renderDelay。 isTargetRes 期用了替身（缩放过渡）→ neededScaling=true（conservation 不清其他分辨率）。</summary>
    private int PaintTile(Rect isect, int pageNo, TilePosition tile, Rect tileOnScreenFull,
        float zoom, bool renderMissing, bool isTargetRes, ref bool neededScaling)
    {

        BitmapCacheEntry? entry;
        lock (_cacheAccess) entry = FindLocked(_host, pageNo, 0, zoom, tile);

        int renderDelay = 0;
        if (entry == null)
        {
            // 未命中 → 任意 zoom 的同位瓦片当替身（缩放过渡帧的来源）。
            if (isTargetRes) neededScaling = true;
            lock (_cacheAccess) entry = FindLocked(_host, pageNo, 0, KInvalidZoom, tile);
            // 保底回退：仅 res0 时，再用专用键 Col=MaxValue 找整页低清底图（与主 res0 隔离，互不顶掉）。
            // res0 的 tileOnScreenFull 即整页矩形，factor/坐标天然正确。
            if (entry == null && tile.Res == 0)
            {
                var baseTile = new TilePosition(0, 0, ushort.MaxValue);
                lock (_cacheAccess) entry = FindLocked(_host, pageNo, 0, KInvalidZoom, baseTile);
            }
            renderDelay = GetRenderDelay(_host, pageNo, tile);
            bool undef = TileRenderDelay.Undefined == renderDelay;
            if (renderMissing && undef && !IsRenderQueueFull)
            {
                RequestRendering(_host, pageNo, tile);
                renderDelay = 1;
            }
        }

        if (entry == null || !entry.HasBitmap)
        {
            bool didReduce = entry != null && ReduceTileSize();
            if (entry != null && !didReduce) renderDelay = TileRenderDelay.Failed;
            else if (0 == renderDelay) renderDelay = 1;
            if (entry != null && !didReduce)
            {
                lock (_cacheAccess) DropCacheEntryLocked(entry);
            }
            return renderDelay;
        }

        // ---- BlitPixmapRegion（RenderCache.cpp:1220-1234）1:1 ----
        // ⚠ source 的坐标单位是【位图像素】，绝不能拿 DIP 偏移直接当源索引 ——
        double bmpW = entry.BitmapW, bmpH = entry.BitmapH;
        double factor = Math.Min(bmpW / tileOnScreenFull.Width, bmpH / tileOnScreenFull.Height);

        // 源起点 = 目标起点相对瓦片原点的偏移 × factor。
        double sx = (isect.X - tileOnScreenFull.X) * factor;
        double sy = (isect.Y - tileOnScreenFull.Y) * factor;
        double sw = isect.Width * factor;
        double sh = isect.Height * factor;

        // 取整（Sumatra 用 int 截断）+ 夹到原位图内：夹掉多少就在 target 同侧裁掉多少
        double x0 = Math.Floor(sx), y0 = Math.Floor(sy);
        double x1 = Math.Round(sx + sw), y1 = Math.Round(sy + sh);
        Rect target = isect;
        if (x0 < 0) { if (factor > 0) { target.X += -x0 / factor; target.Width -= -x0 / factor; } x0 = 0; }
        if (y0 < 0) { if (factor > 0) { target.Y += -y0 / factor; target.Height -= -y0 / factor; } y0 = 0; }
        if (x1 > bmpW) { if (factor > 0) target.Width -= (x1 - bmpW) / factor; x1 = bmpW; }
        if (y1 > bmpH) { if (factor > 0) target.Height -= (y1 - bmpH) / factor; y1 = bmpH; }

        Rect source = new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        if (source.Width < 0.5 || source.Height < 0.5 || target.Width < 0.5 || target.Height < 0.5)
        {
            lock (_cacheAccess) DropCacheEntryLocked(entry);
            return 0;
        }

        _host.DrawTileBitmap(entry, target, source);

        lock (_cacheAccess) DropCacheEntryLocked(entry);
        return 0;
    }

    /// <summary>RenderCache::Paint 1:1：目标层瓦片 BFS，只画视口相交瓦片，未命中请求； gConserveMemory 收尾（FreePage 其他分辨率 + FreeNotVisible）。
    /// boundsOverride 非空 = 外壳冻结帧（右键拖拽缩放）传入的整页冻结矩形：冻结几何与当前视口不在同一坐标系，
    /// 用实时视口裁剪会把缩小/夹边后仍应显示的区域裁成空白；同时跳过按实时几何回收缓存（会误删冻结帧还在用的替身瓦片）。
    /// skipConserve = 仅发渲染请求、不回收缓存（冻结预览保持期间按实时几何请求目标瓦片，仍要保住冻结帧的替身）。</summary>
    public int Paint(int pageNo, Rect pageOnScreen, bool renderMissing, float zoom, Rect? boundsOverride = null, bool skipConserve = false)
    {
        // zoom 由外壳 Draw 显式传入（与 dest 矩形同一来源/同一时刻）——显示端几何与
        // 请求端（_liveZoom）在 ChangeView 异步落地窗口内可能短暂分叉，显示必须自洽。
        ushort targetRes = GetTileRes(pageNo, zoom);
        // 高倍率可见页才补整页低清底图垫缝；低倍率主路径本身就是整页 res0，无需重复渲。
        if (targetRes > 0) EnsureFallbackBase(pageNo);
        ushort maxRes = GetMaxTileRes(pageNo, 0);
        maxRes = Math.Max(maxRes, targetRes);

        // Sumatra 的 pi->pageOnScreen 是整数 Rect（layout 产出）。
        // ⚠ 外壳压在 DrawingSession 上的旋转枢轴必须取【这份取整后矩形】的中心，否则旋转页
        pageOnScreen = new Rect(
            Math.Round(pageOnScreen.X), Math.Round(pageOnScreen.Y),
            Math.Round(pageOnScreen.Width), Math.Round(pageOnScreen.Height));
        Rect bounds = boundsOverride ?? PageFrameViewPort(pageOnScreen);

        var queue = new System.Collections.Generic.List<TilePosition> { new TilePosition(0, 0, 0) };
        int renderDelayMin = TileRenderDelay.Undefined;
        bool neededScaling = false;
        int qi = 0;

        while (qi < queue.Count)
        {
            TilePosition tile = queue[qi++];
            Rect tileOnScreen = GetTileOnScreen(pageNo, zoom, tile, pageOnScreen);
            if (tileOnScreen.IsEmpty)
            {
                renderDelayMin = Math.Min(TileRenderDelay.Failed, renderDelayMin);
                continue;
            }
            tileOnScreen.Intersect(pageOnScreen);
            Rect isect = bounds;
            isect.Intersect(tileOnScreen);
            if (isect.IsEmpty) continue;

            bool isTargetRes = tile.Res == targetRes;
            int renderDelay = PaintTile(isect, pageNo, tile, tileOnScreen, zoom, isTargetRes && renderMissing, isTargetRes, ref neededScaling);
            if (!(isTargetRes && 0 == renderDelay) && tile.Res < maxRes)
            {
                queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2), (ushort)(tile.Col * 2)));
                queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2), (ushort)(tile.Col * 2 + 1)));
                queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2 + 1), (ushort)(tile.Col * 2)));
                queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2 + 1), (ushort)(tile.Col * 2 + 1)));
            }
            if (isTargetRes && renderDelay != 0) neededScaling = true;
            if (renderDelay == TileRenderDelay.Failed || renderDelayMin == TileRenderDelay.Failed)
                renderDelayMin = TileRenderDelay.Failed;
            else
                renderDelayMin = Math.Min(renderDelay, renderDelayMin);
            if (tile.Res > 0 && qi < queue.Count && tile.Res < queue[qi].Res)
                queue.Sort(qi, queue.Count - qi, TileComparer.Instance);
        }

        // 冻结帧期间不回收：FreePageLocked/FreeNotVisible 都按实时几何判断，冻结画面还在用的替身会被当成不可见删掉。
        if (GConserveMemory && boundsOverride == null && !skipConserve)
        {
            if (!neededScaling)
            {
                var tile = new TilePosition(targetRes, ushort.MaxValue, 0);
                lock (_cacheAccess) FreePageLocked(_host, pageNo, tile);
            }
            FreeNotVisible();
        }

        return renderDelayMin;
    }

    /// <summary>收集视口内目标分辨率的瓦片：几何取整/裁剪必须与 Paint 一致，否则判定/请求范围与实际绘制错位。</summary>
    private void CollectVisibleTargetTiles(int pageNo, Rect pageOnScreen, float zoom,
        System.Collections.Generic.List<TilePosition> tiles)
    {
        ushort targetRes = GetTileRes(pageNo, zoom);
        pageOnScreen = new Rect(
            Math.Round(pageOnScreen.X), Math.Round(pageOnScreen.Y),
            Math.Round(pageOnScreen.Width), Math.Round(pageOnScreen.Height));
        Rect bounds = PageFrameViewPort(pageOnScreen);

        var queue = new System.Collections.Generic.List<TilePosition> { new TilePosition(0, 0, 0) };
        int qi = 0;
        while (qi < queue.Count)
        {
            TilePosition tile = queue[qi++];
            Rect tileOnScreen = GetTileOnScreen(pageNo, zoom, tile, pageOnScreen);
            if (tileOnScreen.IsEmpty) continue;
            tileOnScreen.Intersect(pageOnScreen);
            Rect isect = bounds;
            isect.Intersect(tileOnScreen);
            if (isect.IsEmpty) continue;

            if (tile.Res >= targetRes)
            {
                tiles.Add(tile);
                continue;
            }
            queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2), (ushort)(tile.Col * 2)));
            queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2), (ushort)(tile.Col * 2 + 1)));
            queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2 + 1), (ushort)(tile.Col * 2)));
            queue.Add(new TilePosition((ushort)(tile.Res + 1), (ushort)(tile.Row * 2 + 1), (ushort)(tile.Col * 2 + 1)));
        }
    }

    /// <summary>冻结预览解除条件 + GPU 预上传：当前视口内目标分辨率的瓦片是否已全部精确缓存（有图，无替身）；
    /// 已就绪但还没有 GPU 副本的顺手上传（在预览保持帧里分摊，避免切换帧集中拷贝卡顿）。</summary>
    public bool EnsureAllTargetTiles(int pageNo, Rect pageOnScreen, float zoom)
    {
        var tiles = new System.Collections.Generic.List<TilePosition>();
        CollectVisibleTargetTiles(pageNo, pageOnScreen, zoom, tiles);
        bool allReady = true;
        for (int i = 0; i < tiles.Count; i++)
        {
            TilePosition tile = tiles[i];
            BitmapCacheEntry? entry;
            bool ok;
            lock (_cacheAccess)
            {
                entry = FindLocked(_host, pageNo, 0, zoom, tile);
                ok = entry != null && entry.HasBitmap;
                if (!ok && entry != null) DropCacheEntryLocked(entry);
            }
            if (!ok)
            {
                allReady = false;
                continue;
            }
            // 引用计数留在手上（Refs>1）→ 解锁上传期间条目不会被同瓦片新渲染淘汰；上传完再归还引用。
            if (entry!.Gpu == null)
            {
                try { _host.PrepareTileBitmap(entry); } catch { }
            }
            lock (_cacheAccess) DropCacheEntryLocked(entry);
            if (!entry.HasBitmap) allReady = false;
        }
        return allReady;
    }

    private sealed class TileComparer : System.Collections.Generic.IComparer<TilePosition>
    {
        public static readonly TileComparer Instance = new();
        public int Compare(TilePosition a, TilePosition b)
        {
            if (a.Res != b.Res) return a.Res - b.Res;
            if (a.Row != b.Row) return a.Row - b.Row;
            return a.Col - b.Col;
        }
    }

    public bool IsRenderQueueFull => _requestCount == KMaxPageRequests;

    private static int NormalizeRotation(int rotation)
    {
        rotation %= 360;
        if (rotation < 0) rotation += 360;
        if (rotation >= 270) return 270;
        if (rotation >= 180) return 180;
        if (rotation >= 90) return 90;
        return rotation;
    }

    public void Dispose()
    {
        _shouldExit = true;
        int n;
        lock (_requestAccess) n = _nRenderThreads;
        if (n > 0)
        {
            try { _startRendering.Release(n); } catch { }
            for (int i = 0; i < n; i++)
            {
                var t = _renderThreads[i];
                if (t != null && t.IsAlive) { try { t.Join(5000); } catch { } }
                _renderThreads[i] = null;
            }
        }
        _startRendering.Dispose();
        lock (_cacheAccess)
        {
            for (int i = _cacheCount - 1; i >= 0; i--) ReleaseEntryPayload(_cache[i]!);
            Array.Clear(_cache);
            _cacheCount = 0;
        }
    }
}
