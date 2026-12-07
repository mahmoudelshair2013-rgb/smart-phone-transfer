#if FST_G3_REPORT_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async Task RunCopyReviewFixtureAsync()
    {
        if (_layoutAcceptanceActive) return;
        _layoutAcceptanceActive = true;
        AppWindow.Title = "Smart phone transfer — Synthetic Copy Review";
        string? output = null;
        try
        {
            output = RequireCopyReviewFixtureRoot();
            CancellationToken token = _lifetimeCancellation.Token;
            string local = Path.Combine(output, "fixture", "تخزين الكمبيوتر — مسار اصطناعي طويل لاختبار التفاف النص");
            Directory.CreateDirectory(local);
            DeviceIdentity device = new("COPY-REVIEW-SYNTHETIC", "8", "Synthetic");
            CanonicalAndroidPath remote = CanonicalAndroidPath.Parse("/storage/emulated/0/نسخ اصطناعي — مسار الهاتف لاختبار الالتفاف");
            SyntheticRecoveryTransport source = new(device, remote);
            G3ReadOnlyFixturePhone phone = new(source);
            List<AndroidDirectoryEntry> selection = [];
            const string conflictName = "001 — اختلاف مقصود في الملف التجريبي 😀.bin";
            for (int index = 1; index <= 45; index++)
            {
                string name = index == 1 ? conflictName : $"{index:D3} — ملف اصطناعي لاختبار معاينة الأسماء الطويلة.bin";
                CanonicalAndroidPath path = CanonicalAndroidPath.Parse($"{remote.Canonical}/{name}");
                source.Add(path);
                selection.Add(new(path, AndroidDirectoryEntryKind.File));
            }
            string conflictPath = Path.Combine(local, conflictName);
            await using (FileStream file = new(conflictPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.WriteAsync("xyz"u8.ToArray(), token);
            string jobs = Path.Combine(output, "fixture", "Jobs");
            Directory.CreateDirectory(jobs);
            using SqliteTransferJournal journal = new(jobs, requireIndependentAuditWitness: true);
            BatchTransferCoordinator engine = new(phone, phone, new WindowsStageAllocator(), new WindowsFileEvidenceReader(),
                new WindowsSafeCommitService(), journal);
            var plans = await Task.Run(async () =>
            {
                var download = await engine.PlanAsync(TransferDirection.AndroidToWindows, device, remote, local, selection, [], null, token);
                var conflicts = await engine.ReviewFileConflictsAsync(download, null, token);
                if (conflicts.Conflicts.Count != 1) throw new IOException("SYNTHETIC_COPY_REVIEW_CONFLICT_COUNT");
                var downloadKeepBoth = BatchTransferCoordinator.WithKeepBothChoices(conflicts, [conflicts.Conflicts[0].EntryIndex]);
                var upload = await engine.PlanAsync(TransferDirection.WindowsToAndroid, device, remote, local, [], [conflictPath], null, token);
                return (Download: download, WithNameReview: downloadKeepBoth, Conflicts: conflicts, Upload: upload);
            }, token);

            var (before, noExclusive) = CreateCopyPlanPreview(plans.Download, null, []);
            if (noExclusive is not null || string.IsNullOrEmpty(before.SecondaryButtonText)
                || !ReviewTexts(before).Any(static value => value.Contains("12", StringComparison.Ordinal) && value.Contains("45", StringComparison.Ordinal)))
                throw new IOException("SYNTHETIC_COPY_REVIEW_PREVIEW_LIMIT");
            CheckOrdinaryMode(before, "النسخ الموثّق · SHA-256", null, "النسخ السريع إلى الهاتف");
            if (before.Content is not ScrollViewer { Content: StackPanel previewBody }
                || previewBody.Children.OfType<Expander>().SingleOrDefault() is not { IsExpanded: false, Content: null } allPaths)
                throw new IOException("SYNTHETIC_COPY_REVIEW_ALL_PATHS_NOT_LAZY");
            string frozenPlan = plans.Download.Plan.Digest;
            allPaths.IsExpanded = true;
            if (allPaths.Content is not CopyPlanPathsView view || view.Paths.DisplayedItems != 40)
                throw new IOException("SYNTHETIC_COPY_REVIEW_FIRST_PAGE");
            view.Paths.ShowPage(1);
            if (view.Paths.DisplayedItems != 5) throw new IOException("SYNTHETIC_COPY_REVIEW_LAST_PAGE");
            await view.ApplySearchAsync("045");
            if (view.Paths.DisplayedItems != 1) throw new IOException("SYNTHETIC_COPY_REVIEW_SEARCH_MATCH");
            await view.ApplySearchAsync("synthetic-empty-result");
            if (view.Paths.DisplayedItems != 0) throw new IOException("SYNTHETIC_COPY_REVIEW_SEARCH_EMPTY");
            await view.ApplySearchAsync("");
            if (view.Paths.DisplayedItems != 40 || plans.Download.Plan.Digest != frozenPlan)
                throw new IOException("SYNTHETIC_COPY_REVIEW_SEARCH_CHANGED_PLAN");
            await view.FinishSearchAsync();

            List<object> captures = [];
            foreach (ElementTheme theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            foreach (var size in new[] { (Width: 1100, Height: 720), (Width: 440, Height: 400) })
            {
                RootGrid.RequestedTheme = theme;
                double scale = RootGrid.XamlRoot.RasterizationScale;
                AppWindow.Resize(new SizeInt32((int)(size.Width * scale), (int)(size.Height * scale)));
                await Task.Delay(350, token);
                var (download, none) = CreateCopyPlanPreview(plans.WithNameReview, plans.Conflicts, [plans.Conflicts.Conflicts[0].EntryIndex]);
                var (upload, exclusive) = CreateCopyPlanPreview(plans.Upload, null, []);
                if (none is not null || exclusive is null || exclusive.IsChecked != false
                    || plans.Upload.Plan.AndroidPublicationPolicy != AndroidPublicationPolicy.AtomicNoReplace)
                    throw new IOException("SYNTHETIC_COPY_REVIEW_POLICY_NOT_EXPLICIT");
                CheckEndpoints(download, plans.WithNameReview.Plan);
                CheckEndpoints(upload, plans.Upload.Plan);
                if (!ReviewTexts(download).Any(value => value.Contains(plans.Conflicts.Conflicts[0].AlternateRelativePath, StringComparison.Ordinal)))
                    throw new IOException("SYNTHETIC_COPY_REVIEW_NAME_MAPPING_MISSING");
                string prefix = $"{theme}-{size.Width}x{size.Height}";
                captures.Add(await CaptureSyntheticDialogAsync(download, Path.Combine(output, prefix + "-download.png"), checkSecondaryButton: true));
                captures.Add(await CaptureSyntheticDialogAsync(upload, Path.Combine(output, prefix + "-upload-policy.png"),
                    reveal: exclusive, checkSecondaryButton: true));
            }
            var (arabicUpload, firstConsent) = CreateCopyPlanPreview(plans.Upload, null, []);
            CheckOrdinaryMode(arabicUpload, "النسخ الموثّق · SHA-256", "النسخ السريع إلى الهاتف غير متاح", "النسخ السريع إلى الكمبيوتر",
                "لا يبدأ نسخ الملفات المختارة، ولا يُفعّل الإنشاء الحصري تلقائيًا.");
            CheckExclusiveConsent(firstConsent, "لهذه المهمة فقط", "قد يبقى ناقصًا");
            firstConsent!.IsChecked = true;
            var (_, nextConsent) = CreateCopyPlanPreview(plans.Upload, null, []);
            CheckExclusiveConsent(nextConsent, "لهذه المهمة فقط", "قد يبقى ناقصًا");
            if (!TryToggleInterfaceLanguage()) throw new IOException("SYNTHETIC_COPY_REVIEW_LANGUAGE_CHANGE");
            var (english, englishConsent) = CreateCopyPlanPreview(plans.Upload, null, []);
            var (englishDownload, _) = CreateCopyPlanPreview(plans.Download, null, []);
            CheckExclusiveConsent(englishConsent, "for this job only", "incomplete file");
            CheckOrdinaryMode(english, "Verified copy · SHA-256", "Fast copy to phone isn't available", "Fast copy to PC",
                "copying the selected files won't start. Exclusive creation is never enabled automatically.");
            CheckOrdinaryMode(englishDownload, "Verified copy · SHA-256", null, "Fast copy to phone");
            if (!TryToggleInterfaceLanguage()) throw new IOException("SYNTHETIC_COPY_REVIEW_LANGUAGE_RESTORE");
            if (!(await File.ReadAllBytesAsync(conflictPath, token)).AsSpan().SequenceEqual("xyz"u8)
                || Directory.EnumerateFiles(local).Count() != 1)
                throw new IOException("SYNTHETIC_COPY_REVIEW_DESTINATION_CHANGED");
            await using FileStream proof = new(Path.Combine(output, "result.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(proof, new { Status = "PASS", Captures = captures, Directions = 2, PreviewLimit = 12,
                EndpointLabelsMatchPlan = true, UploadExclusiveDefaultUnchecked = true, UploadConsentFreshAndBilingual = true,
                PathsLazyPagedAndSearched = true, PathReviewPreservesPlan = true,
                FastAvailabilityBilingualAndInformational = true, UploadNoAutomaticFallbackExplicit = true,
                OriginalUnchanged = true, TransportStarts = 0 },
                new JsonSerializerOptions { WriteIndented = true }, token);
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            if (output is not null)
                await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new
                {
                    Status = "FAIL", Type = error.GetType().Name, error.HResult,
                    Evidence = error.Message.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? error.Message : "SYNTHETIC_COPY_REVIEW_FAILED",
                    Inner = error.InnerException?.Message is { } inner && inner.StartsWith("SYNTHETIC_", StringComparison.Ordinal) ? inner : null,
                }));
        }
        finally { Close(); }

        static IEnumerable<string> ReviewTexts(ContentDialog dialog) =>
            dialog.Content is ScrollViewer { Content: Panel body } ? TextsIn(body) : [];

        static void CheckOrdinaryMode(ContentDialog dialog, string verified, string? note, string otherDirection, string? noFallback = null)
        {
            string[] lines = ReviewTexts(dialog).ToArray();
            if (dialog.Content is not ScrollViewer { Content: Panel body } || ContainsRadioButton(body)
                || !lines.Contains(verified, StringComparer.Ordinal)
                || (note is not null && lines.Count(line => line.Contains(note, StringComparison.Ordinal)) != 1)
                || lines.Any(line => line.Contains(otherDirection, StringComparison.Ordinal))
                || (noFallback is not null && !lines.Any(line => line.Contains(noFallback, StringComparison.Ordinal))))
                throw new IOException("SYNTHETIC_COPY_REVIEW_ORDINARY_MODE_NOT_EXPLICIT");
        }

        static bool ContainsRadioButton(Panel body) =>
            body.Children.Any(child => child is RadioButton || child is Panel nested && ContainsRadioButton(nested));

        static void CheckExclusiveConsent(CheckBox? option, string scope, string warning)
        {
            if (option is not { IsChecked: false, Content: TextBlock content }
                || !content.Text.Contains(scope, StringComparison.Ordinal)
                || !content.Text.Contains(warning, StringComparison.Ordinal)
                || AutomationProperties.GetName(option) != content.Text)
                throw new IOException("SYNTHETIC_COPY_REVIEW_EXPLICIT_CONSENT_TEXT");
        }

        static IEnumerable<string> TextsIn(Panel body) => body.Children.SelectMany(static item => item switch
        {
            TextBlock text => [text.Text],
            Panel panel => TextsIn(panel),
            _ => [],
        });

        static void CheckEndpoints(ContentDialog dialog, TransferPlan plan)
        {
            string[] displayed = ReviewTexts(dialog).ToArray();
            int source = Array.IndexOf(displayed, plan.Source.Root);
            int destination = Array.IndexOf(displayed, plan.Destination.Root);
            if (source < 1 || destination <= source || !displayed[source - 1].StartsWith("المصدر", StringComparison.Ordinal)
                || !displayed[destination - 1].StartsWith("الوجهة", StringComparison.Ordinal)
                || !displayed.Any(static value => value.Contains("SHA-256", StringComparison.Ordinal))
                || dialog.DefaultButton != ContentDialogButton.Close)
                throw new IOException("SYNTHETIC_COPY_REVIEW_ENDPOINTS_MISMATCH");
        }
    }

    private static string RequireCopyReviewFixtureRoot()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        DirectoryInfo run = app.Parent ?? throw new IOException("SYNTHETIC_COPY_REVIEW_ROOT_MISSING");
        if (app.Name != "app" || !Guid.TryParseExact(run.Name, "N", out Guid id) || id == Guid.Empty
            || run.Parent?.Name != "copy-review-2026-11-26" || run.Parent.Parent?.Name != "artifacts"
            || run.Parent.Parent.Parent is not { } repository
            || !File.Exists(Path.Combine(repository.FullName, "FamilySafeTransfer.slnx"))
            || Directory.Exists(Path.Combine(run.FullName, "fixture")) || File.Exists(Path.Combine(run.FullName, "result.json")))
            throw new IOException("SYNTHETIC_COPY_REVIEW_ROOT_REFUSED");
        for (DirectoryInfo? parent = app; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException("SYNTHETIC_COPY_REVIEW_ROOT_REDIRECTED");
        return run.FullName;
    }
}
#endif
