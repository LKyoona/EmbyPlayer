# 播放器回归检查

在 Windows 桌面会话、.NET 8 SDK 下，从仓库根目录执行。测试会打开独立窗口并播放本地测试视频；不会自动登录 Emby，也不会修改保存的音量。可先把系统声音调低。

```powershell
New-Item -ItemType Directory -Force artifacts/player-quality | Out-Null
ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc2=size=480x270:rate=24 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 45 -c:v libx264 -preset ultrafast -crf 25 -g 24 -c:a aac -movflags +faststart artifacts/player-quality/fixture.mp4
dotnet run --project tools/PlayerSmoke.Check -c Release -- artifacts/player-quality/fixture.mp4
dotnet run --project tools/HttpRangeCache.Check -c Release
```

播放检查读取 VLC 实际状态和时间，并调用播放器的 WPF 命令与快捷键处理器。它不模拟硬件鼠标事件，不测首帧或音画同步延迟。缓存检查验证 HTTP Range 字节块行为，与 Emby 串流端到端测试分开。

任一命令返回非零时不要把该版本标为可发布。真实 Emby 直连／转码、鼠标点击与拖动、多屏缩放和音画同步仍需要独立验收。

## HTTP 直连与 HLS

用上面的命令生成 `fixture.mp4` 后执行：

```powershell
New-Item -ItemType Directory -Force artifacts/player-stream-acceptance/hls | Out-Null
ffmpeg -hide_banner -loglevel error -y -i artifacts/player-quality/fixture.mp4 -c copy -hls_time 2 -hls_list_size 0 -hls_playlist_type vod -hls_segment_filename artifacts/player-stream-acceptance/hls/segment-%03d.ts artifacts/player-stream-acceptance/hls/media.m3u8
python -I tools/PlayerSmoke.Check/stream_fixture.py artifacts/player-quality/fixture.mp4 artifacts/player-stream-acceptance/hls
```

保持服务运行，在另一个终端执行：

```powershell
dotnet run --project tools/PlayerSmoke.Check -c Release -- --streams http://127.0.0.1:18983/
dotnet run --project tools/PlayerSmoke.Check -c Release -- --interactive artifacts/player-quality/fixture.mp4
```

`--streams` 测试真实的 VLC HTTP 读取、直连热跳、HLS 时间戳跳转和暂停恢复；本机服务提供固定的 Emby 风格响应，不会启动真实转码器。`--interactive` 打开已暂停、静音的独立窗口，记录操作后实际 VLC 事件，点返回或关闭窗口结束。它不替你执行物理鼠标操作。测试结束后在服务终端按 Ctrl+C 关闭本机服务。
