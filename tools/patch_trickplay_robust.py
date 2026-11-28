import io

def n(x):
    return x.replace('\r\n', '\n')

p = 'Views/Pages/PlayerPage.xaml.cs'
s = n(io.open(p, encoding='utf-8-sig').read())

# 1) 装载块：加语义校验（宽高比），不吻合则落空并继续走章节降级
old = n('''                sprite.Freeze();

                _trickplay = manifest;
                _trickplaySprite = sprite;
                LogService.Info($"Trickplay previews ready: {manifest.Columns}x{manifest.Rows} tiles of {manifest.TileWidth}x{manifest.TileHeight}, interval {manifest.IntervalMs}ms.");
                return;''')
new = n('''                sprite.Freeze();

                // 语义校验：解码后的宽高比必须与清单网格（列数×格宽 : 行数×格高）吻合，
                // 否则说明字段语义与预期不符 → 裁切必然切进黑区，弃用并走章节降级。
                var expectedW = (double)manifest.TileWidth * manifest.Columns;
                var expectedH = (double)manifest.TileHeight * manifest.Rows;
                var actualRatio = sprite.PixelWidth / (double)sprite.PixelHeight;
                var expectedRatio = expectedW / expectedH;
                if (sprite.PixelWidth < 64 || sprite.PixelHeight < 36 ||
                    Math.Abs(actualRatio - expectedRatio) / expectedRatio > 0.02)
                {
                    LogService.Info($"Trickplay sprite shape mismatch (got {sprite.PixelWidth}x{sprite.PixelHeight}, expected ratio {expectedRatio:0.###}); falling back to chapter previews.");
                }
                else
                {
                    _trickplay = manifest;
                    _trickplaySprite = sprite;
                    LogService.Info($"Trickplay previews ready: {manifest.Columns}x{manifest.Rows} tiles of {manifest.TileWidth}x{manifest.TileHeight}, interval {manifest.IntervalMs}ms.");
                    return;
                }''')
assert old in s, 'load block not found'
s = s.replace(old, new, 1)

# 2) 黑块自检助手
old = n('''    /// <summary>给定秒数的预览缩略图；未就绪返回 null（气泡仍显示时间）。</summary>''')
assert old in s, 'helper anchor not found'
s = s.replace(old, n('''    /// <summary>瓦片降采样亮度检测：接近纯黑视为无效（空瓦片/越界裁切），宁可不显示。</summary>
    private static bool IsNearBlack(BitmapSource src)
    {
        try
        {
            var small = new TransformedBitmap(src, new System.Windows.Media.ScaleTransform(16.0 / src.PixelWidth, 9.0 / src.PixelHeight));
            small.Freeze();
            var px = new byte[16 * 9 * 4];
            small.CopyPixels(px, px.Length, 0);
            double sum = 0;
            for (var i = 0; i < px.Length; i += 4) sum += (px[i] + px[i + 1] + px[i + 2]) / 3.0;
            return sum / (16 * 9) < 6.0;
        }
        catch { return true; }
    }

    /// <summary>给定秒数的预览缩略图；未就绪返回 null（气泡仍显示时间）。</summary>'''), 1)

# 3) 裁切分支：按解码尺寸反推 + 黑块过滤
old = n('''            var index = Math.Clamp((int)(seconds * 1000 / tp.IntervalMs), 0, tp.ThumbnailCount - 1);
            if (_tileCache.TryGetValue(index, out var cached)) return cached;

            // 解码时可能按 DecodePixelWidth 缩放，坐标按比例换算
            var originalW = (double)tp.TileWidth * tp.Columns;
            var originalH = (double)tp.TileHeight * Math.Min(tp.Rows, (tp.ThumbnailCount + tp.Columns - 1) / tp.Columns);
            var kx = sprite.PixelWidth / originalW;
            var ky = sprite.PixelHeight / originalH;
            int col = index % tp.Columns;
            int row = index / tp.Columns;
            if (row >= Math.Ceiling(sprite.PixelHeight / (double)(tp.TileHeight * ky))) row = (int)(sprite.PixelHeight / (tp.TileHeight * ky)) - 1;
            var rect = new Int32Rect(
                (int)Math.Round(col * tp.TileWidth * kx),
                (int)Math.Round(row * tp.TileHeight * ky),
                Math.Max(1, (int)(tp.TileWidth * kx) - 1),
                Math.Max(1, (int)(tp.TileHeight * ky) - 1));
            rect.X = Math.Clamp(rect.X, 0, Math.Max(0, sprite.PixelWidth - rect.Width));
            rect.Y = Math.Clamp(rect.Y, 0, Math.Max(0, sprite.PixelHeight - rect.Height));
            var tile = new CroppedBitmap(sprite, rect);
            _tileCache[index] = tile;
            return tile;''')
assert old in s, 'resolve math not found'
new = n('''            var index = Math.Clamp((int)(seconds * 1000 / tp.IntervalMs), 0, tp.ThumbnailCount - 1);
            if (_tileBlack.Contains(index)) return null;
            if (_tileCache.TryGetValue(index, out var cached)) return cached;

            // 行列由解码后的雪碧图实际尺寸反推（DecodePixelWidth 等比缩放不影响网格划分）
            int cols = Math.Max(1, tp.Columns);
            int totalRows = (int)Math.Ceiling(sprite.PixelHeight / (sprite.PixelWidth * (double)tp.TileHeight / tp.TileWidth));
            if (totalRows <= 0) { _tileBlack.Add(index); return null; }

            int col = index % cols;
            int row = Math.Min(index / cols, totalRows - 1);

            var rect = new Int32Rect(
                (int)Math.Round(col * (double)sprite.PixelWidth / cols),
                (int)Math.Round(row * (double)sprite.PixelHeight / totalRows),
                Math.Max(1, (int)Math.Round((double)sprite.PixelWidth / cols) - 1),
                Math.Max(1, (int)Math.Round((double)sprite.PixelHeight / totalRows) - 1));
            if (rect.X + rect.Width > sprite.PixelWidth || rect.Y + rect.Height > sprite.PixelHeight) { _tileBlack.Add(index); return null; }

            var tile = new CroppedBitmap(sprite, rect);
            if (IsNearBlack(tile)) { _tileBlack.Add(index); return null; }
            tile.Freeze();
            _tileCache[index] = tile;
            return tile;''')
s = s.replace(old, new, 1)

# 4) 章节插图黑块过滤
old = n('''                        img2.Freeze();
                        _chapterImageCache[chapterIndex] = img2;''')
assert old in s, 'chapter cache not found'
s = s.replace(old, n('''                        img2.Freeze();
                        if (!IsNearBlack(img2)) _chapterImageCache[chapterIndex] = img2;'''), 1)

# 5) 字段：黑块负样本集合
old = n('''    private readonly HashSet<int> _chapterImagePending = new();''')
assert old in s, 'pending field not found'
s = s.replace(old, n('''    private readonly HashSet<int> _chapterImagePending = new();
    private readonly HashSet<int> _tileBlack = new();'''), 1)

# 6) 关闭清理黑块缓存
old = n('''        _trickplaySprite = null;
        _trickplay = null;
        _tileCache.Clear();''')
assert old in s, 'close cleanup not found'
s = s.replace(old, n('''        _trickplaySprite = null;
        _trickplay = null;
        _tileCache.Clear();
        _tileBlack.Clear();'''), 1)

io.open(p, 'w', encoding='utf-8', newline='\n').write(s)
print('robust v4 ok')
