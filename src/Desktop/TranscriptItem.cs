using System.ComponentModel;
using System.Windows.Media;
using Arcanum.Core;

namespace Arcanum.Desktop;

internal sealed class TranscriptItem(ChatMessage message, bool temporary = false) : INotifyPropertyChanged
{
    private ChatMessage current = message;
    private bool canRetryEmpty;
    private bool canRevise;
    private bool retryStarting;
    private bool inProject;
    private bool hasProjectResult;
    private bool hasGeneratedMedia;
    private ImageSource? inlineImage;
    private string? modelDisplayName;

    public Guid Id => current.Id;
    public string Text => current.Text;
    internal string? OriginalModelName => current.Model;
    internal string? ModelKey => current.ModelKey;
    internal string? ModelDisplayName
    {
        set
        {
            if (modelDisplayName == value)
                return;
            modelDisplayName = value;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
    }
    public bool HasText => !string.IsNullOrWhiteSpace(current.Text);
    public ReplyStatus Status => current.Status;
    public bool IsUser => current.Role == ChatRole.User;
    public bool IsCompletedReply => current.Role == ChatRole.Assistant && Status == ReplyStatus.Completed;
    public bool IsTemporary { get; } = temporary;
    public bool HasProjectResult => hasProjectResult;
    public bool IsChatImage => current.Role == ChatRole.Assistant && current.Model == MainWindow.ChatImageModelName;
    public ImageSource? InlineImage
    {
        get => inlineImage;
        set
        {
            inlineImage = value;
            PropertyChanged?.Invoke(this, new(nameof(InlineImage)));
        }
    }
    public bool HasGeneratedMedia
    {
        get => hasGeneratedMedia;
        set
        {
            if (hasGeneratedMedia == value)
                return;
            hasGeneratedMedia = value;
            PropertyChanged?.Invoke(this, new(nameof(HasGeneratedMedia)));
        }
    }
    public bool CanSaveProjectNote => inProject && !IsUser && HasText && Status is ReplyStatus.Completed or ReplyStatus.Limited;
    public bool CanRevise
    {
        get => canRevise;
        set
        {
            if (canRevise == value)
                return;
            canRevise = value;
            PropertyChanged?.Invoke(this, new(nameof(CanRevise)));
        }
    }
    public bool IsEmptyReply => !IsUser && Status == ReplyStatus.Empty;
    public bool ShowEmptyRetry => IsEmptyReply && !retryStarting;
    public bool CanRetryEmpty
    {
        get => canRetryEmpty;
        set
        {
            if (canRetryEmpty == value)
                return;
            canRetryEmpty = value;
            PropertyChanged?.Invoke(this, new(nameof(CanRetryEmpty)));
        }
    }
    public string Label => current.Role switch
    {
        ChatRole.User => "You",
        ChatRole.System => "System",
        _ => current.Status switch
        {
            ReplyStatus.Completed => modelDisplayName ?? current.Model ?? "Assistant",
            ReplyStatus.Pending => $"{modelDisplayName ?? "Assistant"} · Generating",
            _ => $"{modelDisplayName ?? "Assistant"} · {current.Status}"
        }
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetProjectActions(bool project, bool hasResult)
    {
        if (inProject != project)
        {
            inProject = project;
            PropertyChanged?.Invoke(this, new(nameof(CanSaveProjectNote)));
        }
        if (hasProjectResult != hasResult)
        {
            hasProjectResult = hasResult;
            PropertyChanged?.Invoke(this, new(nameof(HasProjectResult)));
        }
    }

    public void SetRetryStarting(bool value)
    {
        retryStarting = value;
        PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRetry)));
    }

    public void Update(ChatMessage value)
    {
        var old = current;
        current = value;
        if (old.Text != value.Text)
        {
            PropertyChanged?.Invoke(this, new(nameof(Text)));
            PropertyChanged?.Invoke(this, new(nameof(HasText)));
            PropertyChanged?.Invoke(this, new(nameof(CanSaveProjectNote)));
        }
        if (old.Status != value.Status || old.Model != value.Model)
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        if (old.Model != value.Model)
            PropertyChanged?.Invoke(this, new(nameof(IsChatImage)));
        if (old.Status != value.Status)
        {
            PropertyChanged?.Invoke(this, new(nameof(IsEmptyReply)));
            PropertyChanged?.Invoke(this, new(nameof(IsCompletedReply)));
            PropertyChanged?.Invoke(this, new(nameof(CanSaveProjectNote)));
            PropertyChanged?.Invoke(this, new(nameof(ShowEmptyRetry)));
        }
    }
}
