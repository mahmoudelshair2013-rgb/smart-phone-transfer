#if FST_FAST_COPY_UI_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

/// <summary>Owns an isolated local dialog/engine rehearsal. It never creates MainWindow or USB services.</summary>
internal sealed class FastTreeNameAcceptanceWindow : Window
{
    private readonly StackPanel _body = new() { Padding = new(24), Spacing = 12 };
    private readonly Button _start = new();
    private readonly Button _language = new();
    private readonly TextBlock _heading = new() { FontSize = 26, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource _lifetime = new();
    private bool _started;

    internal FastTreeNameAcceptanceWindow(bool selfTest)
    {
        AppWindow.Title = "Smart phone transfer — Fast Tree Review Lab";
        Content = _body;
        _body.Children.Add(_heading);
        _body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _start, _language } });
        _body.Children.Add(_message);
        RebuildLabels();
        _language.Click += (_, _) =>
        {
            SetLanguage(IsEnglish ? InterfaceLanguage.Arabic : InterfaceLanguage.English);
            RebuildLabels();
        };
        _start.Click += async (_, _) => await RunUserPreviewAsync();
        Closed += (_, _) => _lifetime.Cancel();
        _body.Loaded += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            if (selfTest) await SelfTestAsync();
        };
    }

    private void RebuildLabels()
    {
        _body.FlowDirection = ReadingDirection;
        _language.Content = IsEnglish ? "عربي" : "English";
        _start.Content = L("جرّب مراجعة التعارض", "Try conflict review");
        _message.Text = L("المعاينة تستخدم ملفات اصطناعية فقط على الكمبيوتر.", "This preview uses synthetic files on this PC only.");
        _heading.Text = L("مراجعة تعارضات النسخ السريع", "Fast copy conflict review");
    }

    private async Task RunUserPreviewAsync()
    {
        SetInteractionEnabled(false);
        try
        {
            var result = await ExecuteAsync(FreshChild(RequireLabRoot(), "interactive-" + Guid.NewGuid().ToString("N")), null, _lifetime.Token);
            _message.Text = result.Outcome switch
            {
                "Copied" => L($"نُسخ: {result.Copied} · تخطّي: {result.Skipped}. فُحص الطول فقط.",
                    $"Copied: {result.Copied} · Skipped: {result.Skipped}. Length checked only."),
                "NothingToCopy" => L("تم تخطّي كل الملفات. لم يبدأ النسخ.", "All files were skipped. Copy did not start."),
                _ => L("لم يبدأ النسخ.", "Copy did not start."),
            };
        }
        catch (Exception failure) when (failure is IOException or DomainException or OperationCanceledException or InvalidOperationException)
        { _message.Text = L("لم يكتمل الاختبار. لم يحدث استبدال.", "The test did not complete. No replacement was made."); }
        finally { if (!_lifetime.IsCancellationRequested) SetInteractionEnabled(true); }
    }

    private void SetInteractionEnabled(bool enabled) => _start.IsEnabled = _language.IsEnabled = enabled;

    private async Task SelfTestAsync()
    {
        SetInteractionEnabled(false);
        string? runRoot = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            runRoot = RequireLabRoot();
            List<object> receipts = [];
            foreach (var (scenario, language) in new[] { ("mixed", InterfaceLanguage.Arabic), ("bulk", InterfaceLanguage.English),
                         ("nothing", InterfaceLanguage.English), ("back", InterfaceLanguage.Arabic), ("stale", InterfaceLanguage.English) })
            {
                SetLanguage(language);
                RebuildLabels();
                var result = await ExecuteAsync(FreshChild(runRoot, scenario), scenario, deadline.Token);
                receipts.Add(new { Case = scenario, Locale = LanguageTag, result.Outcome, result.Copied, result.Skipped, result.Payloads });
            }
            WriteReceipt(runRoot, "result.json", new { Status = "PASS", NativeWinUiControls = true, Usb = "NOT_RUN", Cases = receipts });
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            if (runRoot is not null) WriteReceipt(runRoot, "failure.json", new { Status = "FAIL", Type = error.GetType().Name,
                Code = error.Message.StartsWith("SYNTHETIC_TREE_UI_", StringComparison.Ordinal) ? error.Message : "SYNTHETIC_TREE_UI_UNEXPECTED" });
        }
        finally { if (!_lifetime.IsCancellationRequested) Close(); }
    }

    private async Task<CaseResult> ExecuteAsync(string area, string? scenario, CancellationToken token)
    {
        string output = FreshChild(area, "destination"), jobs = FreshChild(area, "jobs"), planning = FreshChild(area, "planning");
        string camera = FreshChild(output, "Camera"), nested = FreshChild(camera, "عينة");
        string rootFile = Path.Combine(output, "root.bin"), clipFile = Path.Combine(nested, "clip.bin");
        string rootAlternate = Path.Combine(output, "root (2).bin"), clipAlternate = Path.Combine(nested, "clip (2).bin");
        byte[] original = [1, 2, 3], claimant = [7, 8, 9];
        await WriteNewAsync(rootFile, original, token);
        await WriteNewAsync(clipFile, original, token);
        var source = new SyntheticSelectedTree(token);
        var admission = FastDownloadAdmission.Capture(SyntheticSelectedTree.Device, Guid.NewGuid(), source.Root, source.Selection, output);
        using var journal = new SqliteTransferJournal(planning);
        BatchTransferCoordinator coordinator = new(source, source, new WindowsStageAllocator(), new WindowsFileEvidenceReader(), new WindowsSafeCommitService(), journal);
        var plan = await coordinator.ObserveFastDescriptorPlanLabAsync(admission, token);
        source.Bind(plan);
        var review = G4DescriptorSelectedTreeWindowsLab.ReviewDestinationNames(plan, token);
        Check(review.Conflicts.Count == 2 && !Directory.EnumerateFileSystemEntries(jobs).Any(), "NAMES_BEFORE_EFFECTS");
        var dialog = new FastTreeNameReviewDialog(_body.XamlRoot, review.Conflicts.Select(static row =>
            new FastCopyNameProposal(row.EntryIndex, row.OriginalRelativePath, row.AlternateRelativePath)).ToArray());
        int rootIndex = review.Conflicts.Single(item => item.OriginalRelativePath == "root.bin").EntryIndex;
        int clipIndex = review.Conflicts.Single(item => item.OriginalRelativePath.EndsWith("clip.bin", StringComparison.Ordinal)).EntryIndex;
        using var cancelDialog = token.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
        Task<ContentDialogResult> showing = dialog.ShowAsync().AsTask();
        FastCopyNameChoice[]? choices;
        if (scenario is null) choices = dialog.ChoicesFor(await showing);
        else
        {
            try
            {
                for (int attempt = 0; dialog.ChoiceFor(clipIndex).ActualWidth <= 0 && attempt < 25; attempt++)
                    await Task.Delay(40, token);
                Check(!dialog.IsPrimaryButtonEnabled && dialog.ChoicesFor(ContentDialogResult.Primary) is null, "INITIAL_DECISIONS_REQUIRED");
                Check(dialog.FlowDirection == ReadingDirection && dialog.Language == LanguageTag && dialog.ChoiceFor(clipIndex).ActualWidth > 0, "NATIVE_LAYOUT");
                Check(dialog.Title is string title && title == (IsEnglish ? "Review name conflicts" : "مراجعة تعارضات الأسماء")
                    && Equals(dialog.ChoiceFor(clipIndex).Items[0], IsEnglish ? "Skip this file" : "تخطّي هذا الملف")
                    && Equals(dialog.ChoiceFor(clipIndex).Items[1], IsEnglish ? "Keep both" : "الاحتفاظ بالنسختين"), "NATIVE_LOCALIZED_LABELS");
                if (scenario == "mixed")
                {
                    dialog.ChoiceFor(rootIndex).SelectedIndex = 0;
                    Check(!dialog.IsPrimaryButtonEnabled && dialog.ChoiceFor(clipIndex).SelectedIndex < 0, "ONE_ROW_ONLY");
                    dialog.ApplyRemaining(keepBoth: true);
                    Check(dialog.ChoiceFor(rootIndex).SelectedIndex == 0 && dialog.ChoiceFor(clipIndex).SelectedIndex == 1, "REMAINING_RETAINS_OVERRIDE");
                }
                else if (scenario != "back") dialog.ApplyRemaining(keepBoth: scenario != "nothing");
                choices = dialog.ChoicesFor(scenario == "back" ? ContentDialogResult.None : ContentDialogResult.Primary);
                Check(scenario == "back" ? choices is null : choices?.Length == 2 && dialog.IsPrimaryButtonEnabled, "DISPATCH_AUTHORIZATION");
            }
            finally { dialog.Hide(); await showing; }
        }
        token.ThrowIfCancellationRequested();
        if (choices is null) return ConfirmNoEffects("Cancelled");
        var approval = review.Approve(choices.Select(static row =>
            new FastDescriptorNameChoiceLab(row.EntryIndex, (FastDescriptorConflictActionLab)row.Action)).ToArray());
        if (approval.Plan.CopiedFiles == 0) return ConfirmNoEffects("NothingToCopy");
        if (scenario == "stale") await WriteNewAsync(clipAlternate, claimant, token);
        G4DescriptorSelectedTreeReceiptLab receipt;
        try { receipt = await G4DescriptorSelectedTreeWindowsLab.CopyWithReviewedNamesAsync(approval, jobs, source, token); }
        catch (IOException error) when (scenario == "stale" && error.Message == "FAST_DESCRIPTOR_TREE_REVIEW_NAMES_CHANGED")
        {
            Check((await File.ReadAllBytesAsync(clipAlternate, token)).AsSpan().SequenceEqual(claimant), "STALE_OCCUPANT_PRESERVED");
            return ConfirmNoEffects("StaleReview");
        }
        Check(receipt.Files == approval.Plan.CopiedFiles && receipt.SkippedFiles == approval.Plan.SkippedFiles
            && receipt.Bytes == approval.Plan.CopyBytes && source.Payloads == receipt.Files, "RESULT_COUNTS");
        Check((await File.ReadAllBytesAsync(rootFile, token)).AsSpan().SequenceEqual(original)
            && (await File.ReadAllBytesAsync(clipFile, token)).AsSpan().SequenceEqual(original), "ORIGINALS_PRESERVED");
        foreach (var decision in approval.Plan.Decisions.Where(row => plan.Snapshot.Plan.Entries[row.EntryIndex].Kind == TransferEntryKind.File))
        {
            if (decision.FinalRelativePath is { } destination)
                Check((await File.ReadAllBytesAsync(Path.Combine(output, destination), token)).AsSpan().SequenceEqual(SyntheticSelectedTree.Bytes), "COPIED_BYTES");
            else Check(!File.Exists(decision.EntryIndex == rootIndex ? rootAlternate : clipAlternate), "SKIPPED_NO_FINAL");
        }
        Check(Directory.Exists(Path.Combine(nested, "Empty")) && !Directory.EnumerateFileSystemEntries(Path.Combine(nested, "Empty")).Any(), "EMPTY_DIRECTORY");
        return new("Copied", receipt.Files, receipt.SkippedFiles, source.Payloads);

        CaseResult ConfirmNoEffects(string outcome)
        {
            Check(source.Payloads == 0 && !File.Exists(rootAlternate) && !Directory.Exists(Path.Combine(nested, "Empty"))
                && !Directory.EnumerateFileSystemEntries(jobs).Any(), "PRECONFIRMATION_EFFECTS");
            return new(outcome, 0, outcome == "NothingToCopy" ? 2 : 0, 0);
        }
    }

    private static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken token)
    {
        await using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, token);
        file.Flush(flushToDisk: true);
    }

    private static string RequireLabRoot()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        var run = app.Parent;
        if (app.Name != "app" || run is null || !Guid.TryParseExact(run.Name, "N", out Guid id) || id == Guid.Empty
            || run.Parent?.Name != "fast-tree-name-ui-2026-12-04" || run.Parent.Parent?.Name != "artifacts"
            || run.Parent.Parent.Parent is not { } repository || !File.Exists(Path.Combine(repository.FullName, "FamilySafeTransfer.slnx")))
            throw new IOException("SYNTHETIC_TREE_UI_RUN_ROOT_REFUSED");
        for (DirectoryInfo? part = app; part is not null; part = part.Parent)
            if ((part.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException("SYNTHETIC_TREE_UI_RUN_ROOT_REDIRECTED");
        return run.FullName;
    }

    private static string FreshChild(string parent, string name)
    {
        if (Path.GetFileName(name) != name || name is "." or "..") throw new IOException("SYNTHETIC_TREE_UI_UNSAFE_NAME");
        string path = Path.Combine(parent, name);
        if (Path.Exists(path)) throw new IOException("SYNTHETIC_TREE_UI_CASE_ALREADY_EXISTS");
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("SYNTHETIC_TREE_UI_CASE_REDIRECTED");
        return path;
    }

    private static void WriteReceipt(string root, string name, object receipt)
    {
        using var file = new FileStream(Path.Combine(root, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(file, receipt);
        file.Flush(flushToDisk: true);
    }

    private static void Check(bool predicate, string code) { if (!predicate) throw new IOException("SYNTHETIC_TREE_UI_" + code); }
    private sealed record CaseResult(string Outcome, int Copied, int Skipped, int Payloads);
}
#endif
