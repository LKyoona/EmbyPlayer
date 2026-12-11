# Emby Remote Player

Windows 桌面级 Emby 媒体客户端，基于 .NET 8、WPF 与 LibVLCSharp 构建。

## v0.11.0.0 — 页面化 UI 骨架重设计
- **架构**：主窗口推翻为「壳 + 页面路由」——`MainWindow` 只保留顶栏 / 图标导航轨 / 全局遮罩与路由器职责，业务全部下沉到 `Views/Pages/` 四个页面控件（ConnectPage 服务器+登录合一、HomePage、BrowsePage、DetailPage）；卡片模板提取为共享字典 `MediaCardTemplates.xaml(.cs)`（x:Class 事件后置突破合并字典限制）。
- **交互骨架**：搜索升级为顶栏常驻（Ctrl+F/K 全局唤起）；返回按钮统一入顶栏；68px 图标导航轨可展开；连接页改为左右分屏（品牌面板 + 列表/登录双态）。
- **仓库瘦身**：清理 dist/.vscode/.zcode/.github/旧入口脚本，根目录只保留唯一启动入口 `启动.cmd`。

## v0.10.0.0 — Aurora 全面重构
- **架构分层**：`MainWindow`（3335 行）与 `PlayerWindow`（2872 行）上帝类拆分为职责明确的 partial 文件；`EmbyApiClient` 拆为 Core/Catalog/Home/Playback 四个分部，新增 `EmbyEndpoints` 端点集中构建器；滚动阻尼提取为可复用组件。功能与行为 100% 保留。
- **主题系统**：新增 `Themes/` 四个资源字典（Palette / Geometry / Controls / PlayerControls），`App.xaml` 收缩为合并字典入口。
- **视觉改版**：Aurora Cinema 设计系统 —— 深空黑曜石底 + 极光蓝紫渐变（#4D8DFF → #8A6CFF），卡片、侧边栏、Hero、详情页与播放器 OSD 全套刷新。

## v0.9.0.1 — 播放链路与稳定性热修复
- **数据层过滤**：针对特定代理源将未刮削电影暴露为“真实 Movie + Folder 壳”导致 410 的问题，查询强制使用 `Recursive=true + IncludeItemTypes=Movie,Series` 类型化过滤。
- **逻辑层下钻**：新增 `ResolvePlayableItemAsync`，点击非直接可播条目自动递归解析到首个可播视频，杜绝抛出不可播放异常。
- **传输层稳定**：移除与边缘 Nginx 互斥的 `:http-continuous` VLC 选项，解决首个 Range 响应后被掐断连接卡在 Opening 的问题。
- **身份合规**：不再默认注入浏览器 UA / Referer，遵守白名单防断流规则；媒体源明确要求时才按需注入。

## v0.9.0.0 — 影视平台级首页升级
- **Hero 轮播看板**：首页顶部 ~440DIP 沉浸式大图展示，双层 450ms 平滑交叉淡入淡出、1600px 高清剧照、透明 Logo（无 Logo 回退大字标题）、评分/类型/时长元数据、三行简介，支持「▶ 立即播放」直达播放器与「ⓘ 更多信息」进详情，8 秒智能轮播。
- **动态内容行引擎**：取代原固定的三行布局，根据数据实时呈现多达 6~8 行平台级内容（空行或异常自动隐藏自愈）：
  - 接着看（NextUp，16:9 横版卡）
  - 继续观看（Resume，带进度条横版卡）
  - 为你推荐（Suggestions，2:3 海报卡）
  - 最新电影（Latest Movies，2:3 海报卡）
  - 最新剧集（Latest Episodes，16:9 横版卡）
  - 高分佳作（Top Rated 7.0+，2:3 海报卡）
  - 分类精选（Genres 智能精选前 3 个类型）
- **接口与缓存规范化**：严格对齐 Emby 官方规范（`IncludeItemTypes` 推荐过滤、`Genres` 名称分类筛选、`HomeFields` 隔离 `Overview` 传输载荷），支持播放结束与推送事件联动局部刷新。
- **双向视口图片调度**：纵向滚动仅对可视区域（±520DIP）内的行触发横向卡片图片加载。

## v0.8.2.19
- 搜索结果按类型分组（电影/剧集/单集/合集/人物），点击人物可查看其作品列表。
- 搜索不再清空返回栈；新增 Ctrl+F / Ctrl+K 全局唤起搜索框（详情页下自动先返回主界面）。
- 新增 dev.cmd / prod.cmd 一站式开发与发布工具：watch / run / pack / verify / clean。

## v0.8.2.13
- 播放三角图标进行光学居中对齐，同时保持 56x56 DIP 点击响应区域。
- 优化媒体浏览卡片、剧集列表及弹出菜单中的中文字体渲染稳定性。
- 移除部分导致高 DPI/GPU 配置下文字栅格化模糊的父级 Popup/标题阴影特效。

## v0.8.2.8 — 控制栏视觉微调
- 紧凑型加粗双尖括号 ±10s 快捷跳转图标，无边框 48px 点击响应区，保留右侧功能图标与完整播放能力。

## v0.8.2.7 — 快进退对称优化
- 快进/快退 10 秒控件采用统一的标准字形，水平镜像翻转实现视觉光学对称。

## v0.8.2.6 — 媒体源切换图标
- 媒体版本切换控件改用固定切换图标，避免误导性的 720/1080/4K 伪标签。

## v0.8.2.5 — 媒体源无缝切换
- 支持在播放器内切换 Emby 不同的媒体版本与流来源，无缝保留当前播放进度与状态。

## v0.8.2.4 — 键盘快捷键与交互优化
- 快捷键支持：Space / Enter / K 播放/暂停；Left / J 后退10秒；Right / L 快进10秒；Up / Down 音量调节；M 静音；F / F11 切换全屏；Esc 关闭浮层或退出全屏；C 切换字幕；Shift+< / Shift+> 调整播放倍速；0-9 快速定位到 0%-90% 进度；Home / End 跳转到开头/结尾；Shift+N / P 切换下一集/上一集。

## v0.8.2.2 — 控制栏右侧点击区域扩展
- 将播放器右侧控制区域扩展为 54×50 DIP 大点击热区，消除按钮之间的死区，支持高分屏下的顺畅悬停与点击反馈。

## v0.8.2.1 — 进度条即点即跳
- 进度条单击（MouseDown）立即发起 Seek 定位，优化拖动判定逻辑。

## v0.8.1.9 — 进度悬停预览高分屏适配
- 修复 Windows DPI 缩放下的时间预览漂移问题，鼠标悬停当前播放头时准确预览当前时间。

## v0.8.1.7 — 剧集面板资源修复
- 恢复延迟创建剧集列表所需的 `EpisodeItemButton` XAML 资源，加入静态资源加载校验。

## v0.8.1.6 — 播放器交互与侧栏收口
- 视频画面点击使用 VideoView 屏幕矩形 + 交互控件排除策略，不再依赖 LibVLC HWND 命中，因此画面非控件区域单击暂停/继续更稳定。
- 播放器移除原生 WPF ToolTip Popup，避免按钮悬停出现白色系统提示板。
- 剧集面板改成更窄的半透明浮层，增加圆角、轻阴影、Hover 和当前集高亮。
- 实时网速移入右侧工具组，降低对画面的干扰。
- 底部控制栏进一步靠近屏幕底部，并重新拉开播放、快进退和音量之间的分组间距。

## v0.8.1 — 流光进度条 UI
- 底部控制区重构：上方工具栏、下方流光感进度轨、跟随节点的悬浮时间戳与胶囊音量条。
- 保持底层播放、MVVM 命令绑定、Seek 行为、控制栏自动隐藏、选集/音轨/字幕与全屏逻辑稳定一致。

## v0.8.0：播放器 MVVM / 真全屏 / 稳定 Slider

- 播放器主控件改用 `PlayerViewModel + INotifyPropertyChanged + ICommand`。
- 顶部与底部全屏统一为同一命令，使用当前显示器物理 Bounds 覆盖任务栏。
- 控制栏严格 3 秒无鼠标移动后淡出，鼠标一动立即恢复。
- Seek/音量 Slider 使用稳定的 WPF Track/Thumb，不再由 Win32 光标轮询改写 Value。
- 时间预览始终跟随实际光标横坐标，拖动松手后才提交 Seek。
- 底部标题按整个播放器宽度真正居中。



## v0.7.4.1：全屏 / 时间轴 / 音量交互修复

- 禁用 WPF ScrollBar 自带的白色右键菜单，右键滚动条不会再出现“滚动到此 / 左边缘 / 向左翻页”等系统菜单。
- 全屏不再使用普通 Maximized 工作区，而是读取当前显示器真实 Bounds，临时移除 WindowChrome 并覆盖任务栏；退出全屏完整恢复窗口状态。
- 缓冲界面只保留“正在缓冲”和真实百分比，不再向普通用户展示“目标 3 秒”、缓存倍数等实现细节。
- 时间轴和音量条使用固定布局尺寸的 Thumb + 安全端点留白，0%/100% 都完整显示。
- Seek 圆点悬停/拖动只缩放内部图形，不再改变 Track 的布局尺寸。
- WPF 拖动与 Win32 鼠标兜底现在互斥，杜绝两套逻辑同时写 PositionSlider 导致进度圆球乱跳。
- 拖动过程中保存独立的目标时间戳，松开后只提交最后一个稳定目标；UI 计时器在拖动期间不会回写进度。
- 音量条扩大有效轨道并支持点击轨道直接定位。

## v0.7.2：Episode 独立缩略图修复

- Episode 卡片统一使用自己的 `ItemId + ImageTags.Primary`，不再错误复用 Series/Season 公共背景图。
- 详情页本季剧集改用 `GetEpisodesAsync(seriesId, seasonId)` 获取每集自身图像元数据。
- 首页继续观看、最新剧集和详情剧集共享同一条 Episode 图片规则。
- 旧错误缓存不会继续命中，因为新请求使用每一集独立的图片缓存 key。


### v0.7.1 播放器交互

- 单击视频画面暂停/继续，并显示居中的短暂播放状态动画。
- 时间轴悬停气泡始终跟随真实光标，拖拽释放后提交固定时间戳；直连源忽略 Seek 时自动回退到 Emby `StartTimeTicks` 流。
- 放大时间轴圆点并增加白色描边，重做 ±10 秒与音量控件。
- 常驻网络信息只显示真实接收速率，缓存/带宽比降级到诊断 Tooltip。
- PlayerWindow 使用 MainWindow Owner 关系，关闭或返回后自动激活原详情/媒体库窗口。


这一版把“切页面就等接口”的模型改成缓存优先：

- 新增服务器+用户隔离的元数据缓存：强类型内存热缓存 + 96 MiB 有界磁盘缓存。
- stale-while-revalidate：新鲜缓存直接显示；过期但仍可用的数据先显示旧值，同时后台刷新，不让页面卡在 Loading。
- 接入 Emby WebSocket 推送：`LibraryChanged` / `UserDataChanged` 只把相关缓存标成 stale，不删除旧快照；下一次读取仍然瞬间显示旧数据并在后台更新。
- WebSocket 是首选 freshness 信号，较长 TTL 只作为断线/不兼容服务器的兜底，因此正常反复切页不会每几十秒重新请求相同接口。
- 同 endpoint 并发请求自动合并，一个请求在飞时其他页面/预取任务直接复用同一 Task。
- 内存命中直接复用已经反序列化的 C# 对象，不重复 JSON 解析。
- 海报卡鼠标停留约 180 ms 自动预热详情/子目录；快速扫过不会批量打接口。
- 详情页渲染后后台预协商 PlaybackInfo；点击播放时复用仍新鲜的协商结果，不重复 POST。
- Browse 返回栈保存完整列表 + 滚动位置，返回上一层不走 HTTP、甚至不走磁盘缓存。
- Busy 遮罩延迟 180 ms：内存/磁盘命中不会闪一下“正在加载”，真正网络等待才出现。
- 播放结束只把会变化的 Item/Resume 数据标记为 stale，不清空最后快照；海报、媒体库结构等稳定数据继续保持热缓存。
- 剧集列表每次最多向 Emby 拉取 50 条并分页聚合；音量条支持鼠标滚轮调节。
- F12 Network Inspector 在打开时会显示 Metadata Cache 命中，并明确区分客户端计时与服务器字段。

> Tsukimi 的 GPLv3 项目只用于研究公开架构/交互思路；本项目没有复制其 GPL 源码，缓存和预取实现为独立 C# 代码，以维持当前 MIT 许可。

## v0.6.4：实时网速 + 精确拖拽 + 剧集控制

- 播放器底部显示当前视频流的实时接收速度（KB/s / MB/s）、VLC 前向缓存秒数，以及相对当前媒体码率的网络余量。
- 时间轴支持点击任意位置、按住连续拖动、松手提交 Seek；悬停/拖动显示深色目标时间浮层，不再使用白色系统提示框。
- Direct/HLS 自动选择 Seek 方式：可随机定位的直连流走 LibVLC Seek，不可 Seek 的流自动使用带 `StartTimeTicks` 的 Emby 兼容流。
- 剧集信息在后台自动补全，轻量列表缺少 SeriesId / SeasonId 时也会尝试恢复剧集按钮；上一集/下一集移入剧集抽屉，底部主控制区更干净。
- 网络测速和剧集接口失败都属于附加能力，不会中断视频主播放链路。

## v0.6.3：缓冲可视化 + 自适应播放器

### v0.6.3 播放体验

- 播放请求、打开媒体、缓冲、自动兼容重试都有明确的加载动画，不再黑屏假死。
- 缓冲百分比来自 LibVLC `Buffering.Cache`；时间轴的浅色缓冲段只表示播放器当前网络缓存窗口，不伪造整部影片的下载进度。
- VOD 自动使用更稳妥的网络缓存窗口：直连至少 3 秒，HLS/服务端兼容流至少 4.5 秒。
- 外挂字幕在首帧播放后再挂载，字幕服务器异常不会阻塞视频首帧。
- 底部控制区重新压缩为更接近流媒体 App 的图标优先布局。


- 播放主链路与字幕/剧集/用户偏好等补充请求解耦，附加接口变慢不会阻塞首帧。
- 严格以 PlaybackInfo/用户 Policy 判断 DirectPlay、DirectStream、Transcoding，服务器不支持的能力不会显示或被调用。
- 动态音轨、字幕、静音、剧集、上一集/下一集、自动连播与运行时总时长回退。
- LibVLC 原生视频 HWND 下使用系统光标位置兜底唤醒控制层，解决控件隐藏后鼠标移动无法恢复。
- 首页/详情滚轮改为原始 Delta 驱动的阻尼滚动，兼容普通滚轮和高精度滚轮/触控板。
- 列表请求保持轻量 Fields；播放级 MediaSources/MediaStreams 只在真正播放时获取。


Windows 桌面 Emby 客户端，基于 .NET 8、WPF、LibVLCSharp。

## v0.5.0：原生详情导航 + 轻量渲染

这一版把详情页从“模态玻璃浮层”改成主窗口内容区里的真正页面导航。

### 详情页

- 点击电影/单集后，当前窗口内容区立即切换到详情页；左上角返回，不创建新窗口、不加整页遮罩、不锁住主页面。
- 返回时直接恢复原 Home / Browse 页面和滚动状态，不重新请求列表。
- Hero 支持 Item Backdrop、Episode ParentBackdrop、Series poster 和 Logo 继承。
- Episode 自动继承 Series 的简介、类型、评分、演职人员等稀疏字段。
- 展示首映日期、评分、时长、清晰度/HDR、类型、播放状态和续播位置。
- 展示全部媒体版本，并随版本切换即时刷新视频、音轨、字幕和文件技术信息。
- 展示章节、当前季剧集、演职人员、相似作品、工作室、制作地区和外部链接。
- “更多信息”继续展示 Item/Server/Parent/Series/Season IDs、入库时间、源尺寸、容器、项目大小/码率、权限、排序信息、Provider IDs、DisplayPreferences、Presentation Key 和 ETag 等接口元数据。
- 技术信息包括分辨率、Codec/Profile/BitDepth、PixelFormat、帧率、HDR/SDR、色彩空间、码率、容器、大小、协议、源类型、默认流 Index、DirectPlay/DirectStream/Transcode 能力、文件名/路径和字幕交付方式。

### 交互与性能

- 删除旧详情页对整个 `AppContentRoot` 动态添加的 `BlurEffect`。
- 删除首页/浏览页每张媒体卡片上的 DropShadowEffect；玻璃层次改用静态半透明边框与渐变。
- 背景光晕由大半径 BlurEffect 改成 RadialGradientBrush，不再实时模糊 600~700px 图层。
- 详情页先立即渲染列表已有数据，再异步补 canonical Item、父 Series、Hero、People、Episodes、Similar。
- Hero 走 Immediate 图片队列；人物、相似作品和剧集缩略图只有接近纵向视口后才开始排队，横向可见项走 Visible、下一小屏走 Prefetch。
- PlaybackInfo 继续保持 lazy：Item 已带 MediaSources 就直接使用，缺失时后台补取。
- Network Inspector 默认只保留轻量 Headers/Timing 元数据；只有打开 F12 调试窗口后，后续请求才抓取并格式化 Response Body，避免正常浏览时把每份 JSON 额外读取/Pretty-print 一遍。
- 进入详情会立即取消 Home/Browse 已不可见的图片等待任务；返回时恢复原页面和滚动位置，只重新调度当前视口图片，不重新请求列表。

### 图片/网络架构

保留 v0.4.x 的 viewport-first 图片系统：

- HTTP/2 优先，可回落 HTTP/1.1；
- Immediate / Visible / Prefetch 三级队列；
- 8 个网络 worker、2 个解码 worker；
- 同图并发请求合并，并支持 Prefetch→Visible/Immediate 优先级提升；
- 最后一个页面消费者离开后，排队/下载中的图片工作会真正取消，不继续浪费带宽；
- 256 / 512 / 1024 / 1600 固定尺寸桶；
- 有界内存 LRU + 磁盘缓存；
- 大列表只创建当前需要的 WPF 卡片。

## 构建 / 运行

需要 Windows x64 和 .NET 8 SDK。**仓库唯一入口：双击根目录 `启动.cmd`** ——
每次双击先执行增量构建，再启动播放器；没有改动时复用已有构建产物。无需额外参数，更新源码后请先退出旧实例再双击。

命令行等价操作：

```text
dotnet build src/EmbyRemotePlayer/EmbyRemotePlayer.csproj -c Release   # 增量构建
artifacts\bin\EmbyRemotePlayer\release\EmbyRemotePlayer.exe            # 直接启动
```

- 构建产物位于 `artifacts\bin\EmbyRemotePlayer\release\`；分发时必须保留该目录整体（含全部 DLL 与 `libvlc\` 原生库）。
- 开发热重载可用 `dotnet watch --project src/EmbyRemotePlayer`（WPF 热重载支持 XAML 热更新）。

## 本地数据

```text
%LOCALAPPDATA%\EmbyRemotePlayer
```

服务器访问令牌使用 Windows 凭据管理器保存。

## 快捷键

- Ctrl+F / Ctrl+K：全局搜索（主界面任意位置唤起搜索框）
- Shift + 鼠标滚轮：横向滚动影片行（首页「继续观看/最新电影/最新剧集」、详情页剧集/人物/相似作品各栏）；不按 Shift 时滚轮滚动整页
- 空格：播放/暂停
- 左/右方向键：后退/前进 10 秒
- 上/下方向键：调节音量
- F 或 F11：全屏
- Esc：退出全屏
- F12：Network Inspector 
