using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async void OnReportHistoryClicked(object sender, RoutedEventArgs e)
    {
#if FST_G2_LIVE_RECOVERY_LAB
        if (UseG2LiveRecoveryLab) return;
#endif
        if (_closed || _layoutAcceptanceActive || _transferInProgress || _dialogOpen || _deviceSwitchInProgress
            || _androidBrowseInProgress || _windowsBrowseInProgress) return;
        _transferInProgress = true;
        UpdateActions();
        CancellationToken token = _lifetimeCancellation.Token;
        try
        {
            // No USB session, filesystem payload observation, repair, or reading the JSON presentation exports.
            using SqliteTransferJournal journal = OpenOwnedJournal();
            JobId? after = null;
            Stack<JobId?> previous = new();
            while (true)
            {
                SavedJobCatalog catalog = await Task.Run(async () =>
                    await journal.ReadSavedJobCatalogAfterAsync(40, after, token), token);
                token.ThrowIfCancellationRequested();
                RecoveryCatalogDialog picker = new(RootGrid.XamlRoot, catalog, forReports: true, hasPreviousPage: previous.Count > 0);
                ContentDialogResult result = await ShowRecoveryDialogAsync(picker, token);
                if (picker.PreviousPageRequested && previous.TryPop(out JobId? prior)) { after = prior; continue; }
                if (result == ContentDialogResult.Secondary && catalog is { OmittedJobs: > 0, Entries.Count: > 0 })
                {
                    previous.Push(after); after = catalog.Entries[^1].JobId;
                    continue;
                }
                if (result != ContentDialogResult.Primary || picker.Selection is not { } reference) return;
                ShowStatus(P("قراءة التقرير السابق…", "Reading the previous report…"), P("مطابقة الأدلة المحفوظة فقط، دون قراءة المصدر أو الوجهة.", "Checking saved evidence only; no source or destination files are read."));
                BatchTransferReport? report = await Task.Run(async () => await journal.ReadCompletedBatchReportAsync(reference, token), token);
                token.ThrowIfCancellationRequested();
                if (report is null)
                {
                    ShowStatus(P("لا يوجد تقرير نهائي لهذه المهمة", "No final report for this job"), P("المحاولة لا تملك تدقيقًا نهائيًا مكتملًا. لم يُفترض نجاح أي ملف.", "This attempt does not have a completed final audit. No file was presumed successful."));
                    return;
                }
                ShowStatus(P("تقرير تاريخي • لم تُفحص الملفات الآن", "Historical report • Files were not checked now"), BatchReportDialog.FileSummaryPhrase(report.Counts));
                await ShowRecoveryDialogAsync(new BatchReportDialog(RootGrid.XamlRoot, report, savedPath: null), token);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsExpected(error))
        {
            if (!_closed) ShowStatus(P("تعذّر اعتماد التقرير السابق", "Could not accept the previous report"),
                P("السجل لا يملك دليلًا مؤكدًا أو تغير أو لم يعد قابلًا للقراءة بأمان. لم يُنفّذ إصلاح أو تعديل.", "The log lacks confirmed evidence, changed, or can no longer be read safely. No repair or change was made."), true);
        }
        finally { _transferInProgress = false; if (!_closed) UpdateActions(); }
    }
}
