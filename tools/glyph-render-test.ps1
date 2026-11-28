Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase, System.Xaml
Add-Type -AssemblyName System.Drawing

# 从 Geometry.xaml 抽取真实几何字符串
$geo = Get-Content 'D:\下载\EmbyPlayer\src\EmbyRemotePlayer\Themes\Geometry.xaml' -Raw -Encoding UTF8
function GetGeo($key) {
    $needle = 'x:Key="' + $key + '"'
    $i = $geo.IndexOf($needle)
    if ($i -lt 0) { throw "geo not found: $key" }
    $start = $geo.IndexOf('>', $i) + 1
    $end = $geo.IndexOf('<', $start)
    return $geo.Substring($start, $end - $start).Trim()
}
$play = GetGeo 'PlayerPlay'
$pause = GetGeo 'PlayerPause'

$ns = 'xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"'

function RenderCase($name, $geoData, $viewboxW, $margin) {
    $xaml = '<Grid ' + $ns + ' Width="96" Height="96" Background="#FF1A0F14">' +
        '<Border Width="72" Height="72" CornerRadius="36" Background="#B20B0F18" BorderBrush="#604D8DFF" BorderThickness="1" HorizontalAlignment="Center" VerticalAlignment="Center"/>' +
        '<Viewbox Width="' + $viewboxW + '" Height="' + $viewboxW + '" Stretch="Uniform" Margin="' + $margin + '" HorizontalAlignment="Center" VerticalAlignment="Center"><Path Fill="White" Stretch="Uniform" Data="' + $geoData + '"/></Viewbox>' +
        '<Line X1="48" Y1="8" X2="48" Y2="88" Stroke="#FF00FF00" StrokeThickness="0.7"/>' +
        '<Line X1="8" Y1="48" X2="88" Y2="48" Stroke="#FF00FF00" StrokeThickness="0.7"/>' +
        '</Grid>'
    $grid = [Windows.Markup.XamlReader]::Parse($xaml)
    $grid.Measure([Windows.Size]::new(96, 96)); $grid.Arrange([Windows.Rect]::new(0, 0, 96, 96))
    $rtb = [Windows.Media.Imaging.RenderTargetBitmap]::new(96, 96, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($grid)
    $enc = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $fs = [IO.File]::Create('D:\下载\EmbyPlayer\render-' + $name + '.png')
    $enc.Save($fs); $fs.Dispose()

    # 像素测量：白色图标 bbox vs 圆心 (48,48)
    $bmp = New-Object System.Drawing.Bitmap('D:\下载\EmbyPlayer\render-' + $name + '.png')
    $minX = 9999; $maxX = -1; $minY = 9999; $maxY = -1
    for ($y = 0; $y -lt 96; $y++) { for ($x = 0; $x -lt 96; $x++) {
        $p = $bmp.GetPixel($x, $y)
        if ($p.R -gt 200 -and $p.G -gt 200 -and $p.B -gt 200) {
            if ($x -lt $minX) { $minX = $x }; if ($x -gt $maxX) { $maxX = $x }
            if ($y -lt $minY) { $minY = $y }; if ($y -gt $maxY) { $maxY = $y }
        } } }
    Write-Host ($name + ': glyph X ' + $minX + '-' + $maxX + ' cx=' + [math]::Round(($minX + $maxX) / 2, 2) + ' (圆心48) dx=' + [math]::Round(($minX + $maxX) / 2 - 48, 2) + ' | Y ' + $minY + '-' + $maxY + ' cy=' + [math]::Round(($minY + $maxY) / 2, 2) + ' dy=' + [math]::Round(($minY + $maxY) / 2 - 48, 2))
    $bmp.Dispose()
}
RenderCase 'play-fixed' $play 24 '5.5,0,0,0'
RenderCase 'pause-fixed' $pause 22 '0,0,0,0'
