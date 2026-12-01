using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Threading;
using Meetu.IssueReporting;

namespace Meetu.App;

public partial class ReportIssueWindow : Window
{
    private readonly ReportDraft draft;
    private readonly Func<string> readDiagnostics;
    private readonly Func<ReportSubmission, CancellationToken, Task<ReportResult>> send;
    private readonly DispatcherTimer retryTimer;
    private CancellationTokenSource? activeSend;
    private bool loadingDiagnostics;
    private bool closed;
    internal bool WasSubmitted { get; private set; }

    internal ReportIssueWindow(ReportDraft draft, Func<string> readDiagnostics, bool hideFromCapture,
        Func<ReportSubmission, CancellationToken, Task<ReportResult>>? send = null)
    {
        this.draft = draft;
        this.readDiagnostics = readDiagnostics;
        this.send = send ?? IssueReportProcess.SendAsync;
        InitializeComponent();
        SummaryBox.Text = draft.Summary;
        DescriptionBox.Text = draft.Message;
        ReplyBox.Text = draft.ReplyTo;
        IncludeLogs.IsChecked = draft.IncludeLogs;
        IncludeLogs.Checked += ChangeDiagnostics;
        IncludeLogs.Unchecked += ChangeDiagnostics;
        SummaryBox.TextChanged += (_, _) => RefreshSeparateReportButton();
        DescriptionBox.TextChanged += (_, _) => RefreshSeparateReportButton();
        ReplyBox.TextChanged += (_, _) => RefreshSeparateReportButton();
        FallbackPanel.Visibility = draft.HasAttemptedSubmission ? Visibility.Visible : Visibility.Collapsed;
        RefreshDiagnostics();
        retryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        retryTimer.Tick += (_, _) => RefreshSendButton();
        RefreshSendButton();
        RefreshSeparateReportButton();
        if (draft.RetryAt is { } retry && retry > DateTimeOffset.UtcNow)
            ShowStatus($"You can retry after {retry.ToLocalTime():G}.");

        Loaded += (_, _) => DescriptionBox.Focus();
        SourceInitialized += (_, _) =>
        {
            if (hideFromCapture && !WindowPrivacy.Apply(this, true))
                ShowStatus("Windows could not hide this dialog from screen sharing. Be careful what you share.");
        };
    }

    private async void ChangeDiagnostics(object sender, RoutedEventArgs e)
    {
        draft.IncludeLogs = IncludeLogs.IsChecked == true;
        if (draft.IncludeLogs && draft.Diagnostics is null && !loadingDiagnostics)
        {
            loadingDiagnostics = true;
            RefreshSendButton();
            try
            {
                var preview = await Task.Run(readDiagnostics);
                if (!closed) draft.Diagnostics = preview;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                JsonException or InvalidDataException or NotSupportedException)
            {
                // Expected diagnostics read failures are reported in the dialog below.
            }
            finally
            {
                loadingDiagnostics = false;
                if (!closed && draft.IncludeLogs && draft.Diagnostics is null)
                {
                    IncludeLogs.IsChecked = false;
                    ShowStatus("A safe diagnostics preview could not be prepared. You can still send the text report.");
                }
            }
        }
        if (closed) return;
        RefreshDiagnostics();
        RefreshSendButton();
        RefreshSeparateReportButton();
        if (DiagnosticsPanel.IsVisible) DiagnosticsPanel.BringIntoView();
    }

    private void RefreshDiagnostics()
    {
        var visible = draft.IncludeLogs && draft.Diagnostics is not null;
        DiagnosticsPanel.Visibility = CopyDiagnosticsButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsPreview.Text = visible ? draft.Diagnostics! : "";
    }

    private void RefreshSendButton()
    {
        var waiting = draft.RetryAt > DateTimeOffset.UtcNow;
        retryTimer.IsEnabled = waiting;
        SendButton.IsEnabled = !WasSubmitted && activeSend is null && !(draft.IncludeLogs && draft.Diagnostics is null) && !waiting;
    }

    private void SaveFields()
    {
        draft.Summary = SummaryBox.Text;
        draft.Message = DescriptionBox.Text;
        draft.ReplyTo = ReplyBox.Text;
    }

    private async void SendReport(object sender, RoutedEventArgs e)
    {
        if (!SendButton.IsEnabled) return;
        SaveFields();
        try
        {
            if (draft.Prepare(out var submission) is { } blocked)
            {
                ShowResult(blocked);
                return;
            }

            using var cancellation = new CancellationTokenSource();
            activeSend = cancellation;
            FormFields.IsEnabled = false;
            FallbackPanel.Visibility = Visibility.Collapsed;
            CloseButton.Content = "_Cancel send";
            RefreshSendButton();
            ShowStatus("Preparing and sending your report…");
            try
            {
                var result = await send(submission, cancellation.Token);
                draft.RecordResult(submission, result);
                if (!closed) ShowResult(result);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (!closed) ShowFailure("Sending was cancelled. Delivery may already have occurred. Retry with the same details to use the same report ID.");
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception or JsonException or UnauthorizedAccessException)
            {
                if (!closed) ShowFailure("The report helper could not complete the request. Retry with the same details or choose Open Public GitHub Issues.");
            }
            finally
            {
                activeSend = null;
                if (!closed)
                {
                    FormFields.IsEnabled = !WasSubmitted;
                    CloseButton.Content = "_Close";
                    RefreshSendButton();
                    if (WasSubmitted) CloseButton.Focus();
                }
            }
        }
        catch (ReportValidationException exception) { ShowFailure(exception.Message); }
    }

    private void ShowResult(ReportResult result)
    {
        WasSubmitted = result.Status is ReportStatus.Submitted or ReportStatus.AlreadySubmitted;
        if (WasSubmitted)
        {
            ShowStatus(result.Status == ReportStatus.Submitted ? "Your report was submitted." : "Your report was already submitted.");
            return;
        }

        var error = result.Status switch
        {
            ReportStatus.InvalidChallenge => "The verification challenge expired or was rejected. Try sending again.",
            ReportStatus.InvalidReport => "The service could not accept this report. Review the fields and try again.",
            ReportStatus.ReportPending => "This report is still being processed. Keep the same details when you retry.",
            ReportStatus.ReportIdConflict => "This ID belongs to an unresolved report with different details. Choose Start Separate Report to give this draft a new ID.",
            ReportStatus.BodyTooLarge => "The report is too large. Shorten it or turn off diagnostics before sending again.",
            ReportStatus.UnsupportedMediaType => "The service rejected the report format. You can copy the report and choose Open Public GitHub Issues.",
            ReportStatus.RateLimited => "The reporting service is limiting requests. Try again later.",
            ReportStatus.DuplicateReport => "An identical report was recently submitted or is still being processed.",
            ReportStatus.DeliveryFailed => "The service could not confirm delivery. Keep the same details when you retry.",
            ReportStatus.ServiceUnavailable => "The reporting service is temporarily unavailable. Try again later.",
            ReportStatus.NetworkError => "Could not reach the reporting service or confirm delivery. Check your connection and retry with the same details.",
            ReportStatus.RetryWindowExpired => "The previous report may already have been delivered. Its retry window has expired. Choose Start Separate Report to give this draft a new ID.",
            _ => "The service returned an unexpected response. Retry with the same details or choose Open Public GitHub Issues."
        };
        if (result.RetryAt is { } retry && retry > DateTimeOffset.UtcNow)
            error += $" You can retry after {retry.ToLocalTime():G}.";
        ShowFailure(error);
    }

    private void ShowFailure(string message)
    {
        FallbackPanel.Visibility = Visibility.Visible;
        RefreshSeparateReportButton();
        ShowStatus(message);
        FallbackPanel.BringIntoView();
    }

    private void RefreshSeparateReportButton()
    {
        SaveFields();
        SeparateReportButton.Visibility = draft.CanStartSeparateReport ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartSeparateReport(object sender, RoutedEventArgs e)
    {
        SaveFields();
        if (!draft.StartSeparateReport()) return;
        RefreshSeparateReportButton();
        RefreshSendButton();
        ShowStatus(draft.RetryAt is { } retry && retry > DateTimeOffset.UtcNow
            ? $"A new report ID is ready. You can send the separate report after {retry.ToLocalTime():G}."
            : "A new report ID is ready. Choose Send report to submit this draft as a separate report.");
        if (SendButton.IsEnabled) SendButton.Focus();
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
        StatusText.BringIntoView();
        if (UIElementAutomationPeer.CreatePeerForElement(StatusText) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void CopyReport(object sender, RoutedEventArgs e)
    {
        SaveFields();
        Copy(draft.CopyReportText(), "Report copied.");
    }

    private void CopyDiagnostics(object sender, RoutedEventArgs e)
    {
        if (draft.IncludeLogs && draft.Diagnostics is { } diagnostics)
            Copy(diagnostics, "Reviewed diagnostics copied.");
    }

    private void Copy(string text, string confirmation)
    {
        try
        {
            Clipboard.SetText(text);
            ShowStatus(confirmation);
        }
        catch (ExternalException) { ShowStatus("The clipboard is unavailable. Try copying again."); }
    }

    private void OpenGitHubIssues(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppUpdates.RepositoryUrl + "/issues") { UseShellExecute = true })?.Dispose(); }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        { ShowStatus("Could not open GitHub Issues in your browser."); }
    }

    private void CloseOrCancel(object sender, RoutedEventArgs e) => CloseOrCancel();

    private void HandleEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseOrCancel();
    }

    private void CloseOrCancel()
    {
        if (activeSend is { } sending) sending.Cancel();
        else Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (activeSend is not { } sending) return;
        e.Cancel = true;
        sending.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        SaveFields();
        if (draft.Diagnostics is null) draft.IncludeLogs = false;
        retryTimer.Stop();
        activeSend?.Cancel();
        base.OnClosed(e);
    }
}
