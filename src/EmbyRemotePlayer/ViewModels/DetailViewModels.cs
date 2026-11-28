namespace EmbyRemotePlayer.ViewModels;

public sealed class DetailPersonViewModel : NotifyObject
{
    private ImageSource? _image;
    private int _imageLoadStarted;

    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string? ImageTag { get; init; }

    public ImageSource? Image
    {
        get => _image;
        set => SetProperty(ref _image, value);
    }

    public bool TryBeginImageLoad() => Interlocked.CompareExchange(ref _imageLoadStarted, 1, 0) == 0;
    public void ResetImageLoad() => Interlocked.Exchange(ref _imageLoadStarted, 0);
}

public sealed record DetailChapterViewModel(string Name, string TimeText, long StartPositionTicks);
public sealed record DetailLinkViewModel(string Name, string Url);
public sealed record DetailInfoRow(string Label, string Value);
public sealed record DetailStreamViewModel(string Title, string Subtitle);

/// <summary>条目页元数据胶囊（年份 / 评分 / 时长 / 分辨率 / 类型…），评分等强调项可覆写配色。</summary>
public sealed record DetailChipViewModel(string Text, string Fore = "#FFD5DDE6", string Background = "#14FFFFFF", string Border = "#24FFFFFF");
