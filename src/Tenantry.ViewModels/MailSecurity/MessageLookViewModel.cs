using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tenantry.Core.Directory;

namespace Tenantry.ViewModels.MailSecurity;

/// <summary>
/// A closer look at one message, on request: its text (shown as plain text, so nothing in it loads
/// or runs), its headers with the sender checks in words, or the message saved as an .eml file.
/// Quarantine reads it from quarantine; message trace reads it from the recipient's mailbox, which
/// only works when the admin can open that mailbox (then <see cref="NotOpen"/> says so instead).
/// </summary>
public sealed partial class MessageLookViewModel(
    Func<CancellationToken, Task<MessageContent>> readBody,
    Func<CancellationToken, Task<string>> readHeaders,
    Func<CancellationToken, Task<byte[]>> export,
    string subject,
    string fallbackName) : ObservableObject
{
    // ---- No access to the mailbox --------------------------------------------------------------

    /// <summary>Why the message can't be opened at all (no access to the mailbox): shown instead of the buttons.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotOpen), nameof(CanLook))]
    public partial string? NotOpen { get; private set; }

    public bool IsNotOpen => NotOpen is not null;

    public bool CanLook => NotOpen is null;

    /// <summary>The error to show for a failed read, or null when it was "no access" (shown once, as <see cref="NotOpen"/>).</summary>
    string? Failure(Exception e, string doing)
    {
        if (e is MailboxNotOpenException)
        {
            NotOpen = e.Message;
            return null;
        }
        return $"Couldn't {doing}: {Friendly.Message(e)}";
    }

    // ---- The message itself -----------------------------------------------------------------

    [ObservableProperty]
    public partial bool IsLoadingBody { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBody))]
    public partial string? Body { get; private set; }

    public bool HasBody => Body is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachments))]
    public partial string? AttachmentsText { get; private set; }

    public bool HasAttachments => AttachmentsText is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBodyError))]
    public partial string? BodyError { get; private set; }

    public bool HasBodyError => BodyError is not null;

    /// <summary>Reads the message. Shown as plain text: nothing in it loads or runs.</summary>
    [RelayCommand]
    async Task ShowMessage()
    {
        if (IsLoadingBody || IsNotOpen)
            return;
        IsLoadingBody = true;
        BodyError = null;
        try
        {
            var content = await readBody(CancellationToken.None);
            var text = content.IsHtml ? PlainText.FromHtml(content.Body) : content.Body.Trim();
            AttachmentsText = content.Attachments.Count == 0 ? null : "Attachments: " + string.Join(", ", content.Attachments);
            Body = text.Length == 0 ? "(The message has no text.)" : text;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            BodyError = Failure(e, "read the message");
        }
        finally
        {
            IsLoadingBody = false;
        }
    }

    // ---- Headers: the sender checks and Microsoft's verdict, in words --------------------------

    public ObservableCollection<VerdictRow> Verdicts { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeaders))]
    public partial string? Headers { get; private set; }

    public bool HasHeaders => Headers is not null;

    [ObservableProperty]
    public partial bool IsLoadingHeaders { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeadersError))]
    public partial string? HeadersError { get; private set; }

    public bool HasHeadersError => HeadersError is not null;

    /// <summary>The full headers, shown on request under the checks.</summary>
    [ObservableProperty]
    public partial bool ShowRawHeaders { get; set; }

    public bool HasNoVerdicts => HasHeaders && Verdicts.Count == 0;

    [RelayCommand]
    async Task ShowHeaders()
    {
        if (IsLoadingHeaders || IsNotOpen)
            return;
        IsLoadingHeaders = true;
        HeadersError = null;
        try
        {
            var text = await readHeaders(CancellationToken.None);
            Verdicts.Clear();
            foreach (var v in MessageHeaders.Verdicts(text))
                Verdicts.Add(new VerdictRow(v.Check, v.Result, v.Meaning, v.Good switch { true => BadgeKind.Success, false => BadgeKind.Danger, _ => BadgeKind.Neutral }));
            Headers = text;
            OnPropertyChanged(nameof(HasNoVerdicts));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            HeadersError = Failure(e, "read the headers");
        }
        finally
        {
            IsLoadingHeaders = false;
        }
    }

    [RelayCommand]
    void CopyHeaders()
    {
        if (Headers is not null)
            Platform.CopyText(Headers);
    }

    // ---- Download --------------------------------------------------------------------------

    [ObservableProperty]
    public partial bool IsDownloading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadNote))]
    public partial string? DownloadNote { get; private set; }

    public bool HasDownloadNote => DownloadNote is not null;

    /// <summary>Saves it as an .eml file. It may be malicious: open it with care.</summary>
    [RelayCommand]
    async Task Download()
    {
        if (IsDownloading || IsNotOpen)
            return;
        IsDownloading = true;
        DownloadNote = null;
        try
        {
            var bytes = await export(CancellationToken.None);
            var saved = await Platform.SaveFile(FileName(subject, fallbackName) + ".eml", "Email Message", "eml", bytes);
            DownloadNote = saved ? "Saved. It may be harmful: open it only on a computer you can afford to lose, or inspect it as text." : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            DownloadNote = Failure(e, "download it");
        }
        finally
        {
            IsDownloading = false;
        }
    }

    /// <summary>A file name from a subject: characters no file system takes become dashes, long ones are cut.</summary>
    public static string FileName(string subject, string fallback)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':']).ToHashSet();
        var name = new string([.. subject.Select(c => bad.Contains(c) ? '-' : c)]).Trim(' ', '.', '-');
        return name.Length == 0 ? fallback : name.Length > 80 ? name[..80].Trim() : name;
    }
}
