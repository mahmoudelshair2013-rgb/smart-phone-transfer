#if FST_FAST_COPY_UI_LAB
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using FamilySafeTransfer.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

/// <summary>Native synthetic-only mode integration. This window has no route to USB or personal destinations.</summary>
internal sealed class FastCopyAcceptanceWindow : Window
{
    private readonly StackPanel _body = new() { Spacing = 12, Padding = new(24), FlowDirection = FlowDirection.RightToLeft };
    private readonly RadioButton _strict = new() { Content = "نسخ بتحقق كامل — SHA-256", GroupName = "CopyMode", IsChecked = true };
    private readonly RadioButton _fast = new() { Content = "نسخ سريع — فحص الطول فقط", GroupName = "CopyMode" };
    private readonly TextBlock _scope = Label("");
    private readonly TextBlock _state = Label("اختر المسار قبل بدء نسخ الملفات الاصطناعية.");
    private readonly TextBlock _file = Label("");
    private readonly ProgressBar _jobBar = new() { Visibility = Visibility.Collapsed };
    private readonly ProgressBar _fileBar = new() { Visibility = Visibility.Collapsed };
    private readonly Button _start = new() { Content = "ابدأ نسخة الاختبار" };
    private readonly Button _cancel = new() { Content = "إلغاء", IsEnabled = false };
    private readonly StackPanel _report = new() { Spacing = 6 };
    private readonly bool _selfTest;
    private CancellationTokenSource? _active;
    private bool _started;
    private bool _closed;
    private bool _fastAdmitted;

    internal FastCopyAcceptanceWindow(bool selfTest)
    {
        _selfTest = selfTest;
        AppWindow.Title = "Smart phone transfer — مختبر اختيار المسار";
        TextBlock heading = Label("اختيار طريقة النسخ");
        heading.FontSize = 26;
        foreach (UIElement item in new UIElement[] { heading,
            Label("نسخة اختبارية • ملفات اصطناعية فقط • نقل من هاتف محاكى إلى Windows • لا اتصال بهاتف أو إنترنت"),
            _strict, Label("يفحص المحتوى؛ الموجود المطابق لا يُعاد نسخه."), _fast,
            Label("يفحص اكتمال الطول ولا يثبت تطابق المحتوى. لا حذف للأصول أو استبدال للملفات الموجودة."), _scope,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _start, _cancel } }, _state,
            _jobBar, _file, _fileBar, _report }) _body.Children.Add(item);
        Content = new ScrollViewer { Content = _body, HorizontalScrollMode = ScrollMode.Disabled };
        SetCapability(TransferDirection.AndroidToWindows, admittedNtfsFixture: true);
        _start.Click += async (_, _) => await StartInteractiveAsync();
        _cancel.Click += (_, _) => _active?.Cancel();
        Closed += (_, _) => { _closed = true; _active?.Cancel(); };
        _body.Loaded += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            if (_selfTest) await RunAcceptanceAsync();
            else
            {
                try { _ = RequireRunRoot(); }
                catch (IOException) { _start.IsEnabled = false; _state.Text = "افتح المختبر من مجلد الاختبار المعزول داخل المشروع."; }
            }
        };
    }

    private enum CopyRoute { Strict, Fast }
    private enum ScriptedChoice { One, All }

    private void SetCapability(TransferDirection direction, bool admittedNtfsFixture)
    {
        _fastAdmitted = direction == TransferDirection.AndroidToWindows && admittedNtfsFixture;
        _fast.IsEnabled = _fastAdmitted;
        // A previously selected but now unavailable route stays invalid, never implicitly runs strict.
        _scope.Text = _fastAdmitted ? "السريع متاح لنطاق الاختبار المحلي فقط." : "السريع غير متاح لهذا الاتجاه أو لهذه الوجهة؛ اختر التحقق الكامل صراحةً.";
    }

    private CopyRoute ReadChoice()
    {
        if (_fast.IsChecked == true)
        {
            if (!_fastAdmitted) throw new DomainException("SYNTHETIC_FAST_UI_ROUTE_UNAVAILABLE");
            return CopyRoute.Fast;
        }
        if (_strict.IsChecked == true) return CopyRoute.Strict;
        throw new DomainException("SYNTHETIC_FAST_UI_ROUTE_NOT_SELECTED");
    }

    private async Task StartInteractiveAsync()
    {
        if (_active is not null) return;
        using var running = new CancellationTokenSource();
        _active = running;
        _start.IsEnabled = false;
        _strict.IsEnabled = _fast.IsEnabled = false;
        _cancel.IsEnabled = true;
        try
        {
            CopyRoute route = ReadChoice();
            string area = FreshChild(RequireRunRoot(), "interactive-" + Guid.NewGuid().ToString("N"));
            _ = await ExecuteAsync(route, area, null, lateClaim: false, running.Token);
        }
        catch (OperationCanceledException) { if (!_closed) _state.Text = "أُلغي الاختبار. ما تم تأكيده يظل في مجلد الاختبار."; }
        catch (Exception e) when (e is IOException or DomainException or InvalidOperationException or UnauthorizedAccessException)
        { if (!_closed) _state.Text = "تعذّر إكمال الاختبار؛ لم يحدث استبدال ولم يجرِ تغيير المسار تلقائيًا."; }
        finally
        {
            _active = null;
            if (!_closed)
            {
                _cancel.IsEnabled = false; _start.IsEnabled = _strict.IsEnabled = true;
                _fast.IsEnabled = _fastAdmitted; _fileBar.Visibility = Visibility.Collapsed;
                if (_jobBar.IsIndeterminate) _jobBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task<RunResult?> ExecuteAsync(CopyRoute route, string area, ScriptedChoice? script, bool lateClaim, CancellationToken token)
    {
        _report.Children.Clear();
        _jobBar.Value = 0;
        _jobBar.Visibility = Visibility.Visible;
        _jobBar.IsIndeterminate = true;
        _state.Text = route == CopyRoute.Strict ? "تجهيز خطة التحقق الكامل…" : "جرد الأسماء والأطوال للمسار السريع…";
        string destination = FreshChild(area, "destination");
        string evidence = FreshChild(area, "evidence");
        using var journal = new SqliteTransferJournal(FreshChild(area, "strict-jobs"), requireIndependentAuditWitness: true);
        var source = new FastCopySyntheticSource();
        await WriteExclusiveAsync(Path.Combine(destination, FastCopySyntheticSource.EqualName), FastCopySyntheticSource.Existing, token);
        await WriteExclusiveAsync(Path.Combine(destination, FastCopySyntheticSource.DifferentName), FastCopySyntheticSource.OldConflict, token);
        BatchTransferCoordinator coordinator = new(source, source, new WindowsStageAllocator(), new WindowsFileEvidenceReader(), new WindowsSafeCommitService(), journal);
        using var progress = new CoalescedTransferProgress(DispatcherQueue, Present);
        BatchTransferReport? strictReport = null;
        FastDownloadLabReport? fastReport = null;
        int stagedUpdates = 0;
        IReadOnlyList<BatchFileConflict> conflicts;
        int[]? choices;
        if (route == CopyRoute.Strict)
        {
            BatchTransferPlan draft = await Task.Run(async () => await coordinator.PlanAsync(TransferDirection.AndroidToWindows,
                FastCopySyntheticSource.Device, FastCopySyntheticSource.Root, destination, source.Selection(), [], progress, token), token);
            BatchConflictReview review = await Task.Run(async () => await coordinator.ReviewFileConflictsAsync(draft, null, token), token);
            conflicts = review.Conflicts;
            choices = await ChooseNamesAsync(conflicts, route, script, token);
            if (choices is null) { _state.Text = "أُلغيت الخطة؛ لم يبدأ النسخ."; return null; }
            BatchTransferPlan approved = BatchTransferCoordinator.WithKeepBothChoices(review, choices);
            var result = await Task.Run(async () => await coordinator.ExecuteAsync(approved, progress, token), CancellationToken.None);
            strictReport = result.Report ?? throw new IOException("SYNTHETIC_FAST_UI_STRICT_REPORT_MISSING");
            _ = await LocalBatchReportWriter.WriteNewAsync(evidence, strictReport, CancellationToken.None);
        }
        else
        {
            FastDownloadPlanningSnapshot draft = await Task.Run(async () => await coordinator.ObserveFastDownloadPlanAsync(
                FastCopySyntheticSource.Device, FastCopySyntheticSource.Root, destination, source.Selection(), token), token);
            FastNameReviewLab review = await Task.Run(async () => await coordinator.ReviewFastNamesLabAsync(draft, token), token);
            conflicts = review.Conflicts;
            choices = await ChooseNamesAsync(conflicts, route, script, token);
            if (choices is null) { _state.Text = "أُلغيت الخطة؛ لم يبدأ النسخ."; return null; }
            FastDownloadPlanningSnapshot approved = BatchTransferCoordinator.WithFastKeepBothChoicesLab(review, choices);
            if (lateClaim)
            {
                string alternative = conflicts.Single(row => row.OriginalRelativePath == FastCopySyntheticSource.DifferentName).AlternateRelativePath;
                source.BeforeFastReceipt = () =>
                {
                    source.BeforeFastReceipt = null;
                    using FileStream claimant = new(Path.Combine(destination, alternative), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    claimant.Write("late"u8);
                };
            }
            var fastProgress = new InlineProgress<FastDownloadLabProgress>(sample =>
            {
                if (sample is { Phase: FastDownloadLabPhase.Copying, StagedBytes: > 0 }) stagedUpdates++;
                progress.Report(new(sample.Phase.ToString(), sample.HandledFiles, sample.PlannedFiles, sample.CurrentFile ?? "",
                    sample is { PlannedBytes: > 0, StagedBytes: long written } ? 100.0 * written / sample.PlannedBytes.Value : null)
                { CurrentStagedBytes = sample.StagedBytes, CurrentFilePlannedBytes = sample.PlannedBytes });
            });
            fastReport = await Task.Run(async () => await WindowsFastDownloadLab.ExecuteReportedLabAsync(approved, source, evidence,
                FastDownloadCollisionChoice.SkipWithoutComparing, fastProgress, token), CancellationToken.None);
            await WriteExclusiveAsync(Path.Combine(evidence, "fast-result.json"), JsonSerializer.SerializeToUtf8Bytes(fastReport), CancellationToken.None);
        }
        progress.Dispose();
        if (!_closed) RenderResult(strictReport, fastReport);
        return new(route, destination, strictReport, fastReport, conflicts.Count, choices.Length,
            source.ContentReads, source.StrictPayloads, source.FastPayloads, stagedUpdates);
    }

    private async Task<int[]?> ChooseNamesAsync(IReadOnlyList<BatchFileConflict> conflicts, CopyRoute route, ScriptedChoice? script, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (conflicts.Count == 0) return [];
        StackPanel body = new() { Spacing = 10, FlowDirection = FlowDirection.RightToLeft };
        body.Children.Add(Label(route == CopyRoute.Fast ? "الأسماء التالية موجودة. لم يُفحص المحتوى. اترك الملف غير محدد لتخطّيه."
            : "المحتوى مختلف في الأسماء التالية. اترك الملف غير محدد ليظهر التعارض في التقرير."));
        CheckBox all = new() { Content = "الاحتفاظ بالنسختين لكل التعارضات" };
        body.Children.Add(all);
        var rows = conflicts.Select(item => (item.EntryIndex, Check: new CheckBox
        { Content = Label($"{item.OriginalRelativePath} → {item.AlternateRelativePath}", FlowDirection.LeftToRight) })).ToArray();
        foreach (var row in rows) body.Children.Add(row.Check);
        all.Checked += (_, _) => { foreach (var row in rows) row.Check.IsChecked = true; };
        all.Unchecked += (_, _) => { foreach (var row in rows) row.Check.IsChecked = false; };
        ContentDialog dialog = new()
        {
            XamlRoot = _body.XamlRoot, FlowDirection = FlowDirection.RightToLeft, Title = "مراجعة الأسماء الموجودة",
            PrimaryButtonText = "ابدأ النسخ", CloseButtonText = "رجوع", DefaultButton = ContentDialogButton.Close,
            Content = new ScrollViewer { Content = body, MaxHeight = 340, HorizontalScrollMode = ScrollMode.Disabled },
        };
        using var cancelDialog = token.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
        if (script is { } selection)
        {
            Task<ContentDialogResult> showing = dialog.ShowAsync().AsTask();
            await Task.Delay(120, token);
            if (selection == ScriptedChoice.All) all.IsChecked = true;
            else rows[^1].Check.IsChecked = true;
            int[] selected = Selected();
            dialog.Hide();
            await showing;
            return selected;
        }
        ContentDialogResult choice = await dialog.ShowAsync();
        token.ThrowIfCancellationRequested();
        return choice == ContentDialogResult.Primary ? Selected() : null;

        int[] Selected() => rows.Where(static row => row.Check.IsChecked == true).Select(static row => row.EntryIndex).ToArray();
    }

    private void Present(BatchTransferProgress progress)
    {
        if (_closed) return;
        _state.Text = progress.Phase switch
        {
            "Copying" or "Transfer" => "نسخ إلى ملف مؤقت…",
            "Checking" => "فحص الطول والاتصال قبل إظهار الملف…",
            "FinalReview" => "مراجعة الأسماء والنتائج النهائية…",
            "VerifySource" or "VerifyStage" or "VerifyingFinal" => "فحص محتوى الملف…",
            "FinalAudit" or "SealAudit" => "التدقيق النهائي…",
            _ => "معالجة خطة النسخ…",
        };
        if (progress.TotalFiles > 0) _state.Text += $" {progress.CompletedFiles}/{progress.TotalFiles}";
        _file.Text = progress.CurrentFilePlannedBytes is long length && progress.CurrentStagedBytes is long written
            ? $"{BatchSizeText.Format(written)} / {BatchSizeText.Format(length)}" : "";
        _fileBar.Visibility = progress.Percentage.HasValue ? Visibility.Visible : Visibility.Collapsed;
        _fileBar.Value = Math.Clamp(progress.Percentage ?? 0, 0, 100);
    }

    private void RenderResult(BatchTransferReport? strict, FastDownloadLabReport? fast)
    {
        _file.Text = "";
        _fileBar.Visibility = Visibility.Collapsed;
        bool complete = strict?.Outcome == JobOutcome.Verified || fast?.Outcome is FastDownloadLabOutcome.CompletedWithoutContentCheck or FastDownloadLabOutcome.CompletedWithSkips;
        _jobBar.IsIndeterminate = false;
        _jobBar.Value = complete ? 100 : 0;
        _jobBar.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        if (strict is not null)
        {
            _state.Text = BatchReportDialog.OutcomeTitle(strict.Outcome);
            _report.Children.Add(Label(BatchReportDialog.FileSummary(strict.Counts)));
            foreach (var item in strict.ReadPage(0).Items) _report.Children.Add(Label($"{StrictRow(item.Outcome)} — {item.DestinationRelativePath}"));
        }
        else if (fast is not null)
        {
            _state.Text = complete ? "انتهى النسخ السريع — فحص الطول فقط" : "النسخ السريع لم يكتمل أو يحتاج مراجعة";
            _report.Children.Add(Label("لم تُقارن بصمات المحتوى، والتخطي بسبب الاسم لا يعني التطابق."));
            foreach (var item in fast.Items) _report.Children.Add(Label($"{FastRow(item.State)} — {item.DestinationRelativePath}"));
        }
    }

    private static string FastRow(FastDownloadLabItemState state) => state switch
    {
        FastDownloadLabItemState.CopiedLengthChecked => "نُسخ وفُحص الطول",
        FastDownloadLabItemState.SkippedExistingUncompared => "تخطٍّ بسبب الاسم بلا مقارنة",
        FastDownloadLabItemState.DirectoryReady => "مجلد جاهز",
        FastDownloadLabItemState.NotStarted => "لم يبدأ",
        _ => "لم يتأكد",
    };

    private static string StrictRow(BatchReportEntryOutcome state) => state switch
    {
        BatchReportEntryOutcome.CopiedAndChecked => "نُسخ وتحقق المحتوى",
        BatchReportEntryOutcome.ExistingAndChecked => "موجود ومطابق",
        BatchReportEntryOutcome.Conflict => "تعارض بلا استبدال",
        _ => "مجلد أو عنصر لم يتأكد",
    };

    private async Task RunAcceptanceAsync()
    {
        string? root = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _active = deadline;
        _start.IsEnabled = false;
        try
        {
            root = RequireRunRoot();
            Check(ReadChoice() == CopyRoute.Strict, "DEFAULT");
            _fast.IsChecked = true;
            SetCapability(TransferDirection.WindowsToAndroid, true);
            Check(!_fast.IsEnabled, "UPLOAD_GATE");
            try { _ = ReadChoice(); throw new IOException("SYNTHETIC_FAST_UI_SILENT_FALLBACK"); }
            catch (DomainException) { }
            SetCapability(TransferDirection.AndroidToWindows, false);
            Check(!_fast.IsEnabled, "DESTINATION_GATE");
            SetCapability(TransferDirection.AndroidToWindows, true);

            List<object> rows = [];
            (string Label, CopyRoute Route, ScriptedChoice Choice, bool Late)[] scenarios = [ ("strict-one", CopyRoute.Strict, ScriptedChoice.One, false),
                ("fast-one", CopyRoute.Fast, ScriptedChoice.One, false), ("fast-all", CopyRoute.Fast, ScriptedChoice.All, false),
                ("fast-late-name", CopyRoute.Fast, ScriptedChoice.One, true) ];
            foreach (var sample in scenarios)
            {
                _strict.IsChecked = sample.Route == CopyRoute.Strict;
                _fast.IsChecked = sample.Route == CopyRoute.Fast;
                var result = await ExecuteAsync(ReadChoice(), FreshChild(root, sample.Label), sample.Choice, sample.Late, deadline.Token)
                    ?? throw new IOException("SYNTHETIC_FAST_UI_UNEXPECTED_SELECTION_CANCEL");
                await ConfirmOutputAsync(result, sample.Choice, sample.Late, deadline.Token);
                if (sample.Route == CopyRoute.Strict)
                    Check(_state.Text.Contains("التدقيق", StringComparison.Ordinal), "STRICT_TEXT");
                else
                    Check(_state.Text.Contains("فحص الطول فقط", StringComparison.Ordinal)
                        && !_report.Children.OfType<TextBlock>().Any(x => x.Text.Contains("موجود ومطابق", StringComparison.Ordinal)), "FAST_TEXT");
                rows.Add(new { sample.Label, result.Conflicts, result.Selected, result.HashReads, result.StrictPayloads, result.FastPayloads,
                    result.StagedUpdates, StrictResult = result.Strict?.Outcome.ToString(), FastResult = result.Fast?.Outcome.ToString() });
            }
            await WriteExclusiveAsync(Path.Combine(root, "result.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                Status = "PASS", SyntheticOnly = true, RealPhone = "NOT_RUN", Release = "NOT_RUN", NativeWinUiControls = true,
                NoSilentFallback = true, Cases = rows,
            }), deadline.Token);
        }
        catch (Exception e)
        {
            Environment.ExitCode = 1;
            if (root is not null) await WriteExclusiveAsync(Path.Combine(root, "failure.json"), JsonSerializer.SerializeToUtf8Bytes(new
            { Status = "FAIL", Type = e.GetType().Name, Code = e.Message.StartsWith("SYNTHETIC_FAST_UI_", StringComparison.Ordinal) ? e.Message : "SYNTHETIC_FAST_UI_FAILED", e.HResult }), CancellationToken.None);
        }
        finally { _active = null; if (!_closed) Close(); }
    }

    private static async Task ConfirmOutputAsync(RunResult result, ScriptedChoice choice, bool late, CancellationToken token)
    {
        byte[] existing = await File.ReadAllBytesAsync(Path.Combine(result.Destination, FastCopySyntheticSource.EqualName), token);
        byte[] conflict = await File.ReadAllBytesAsync(Path.Combine(result.Destination, FastCopySyntheticSource.DifferentName), token);
        byte[] alt = await File.ReadAllBytesAsync(Path.Combine(result.Destination, "02-conflict (2).bin"), token);
        byte[] copied = await File.ReadAllBytesAsync(Path.Combine(result.Destination, FastCopySyntheticSource.NewName), token);
        var expected = new FastCopySyntheticSource();
        Check(existing.AsSpan().SequenceEqual(FastCopySyntheticSource.Existing) && conflict.AsSpan().SequenceEqual(FastCopySyntheticSource.OldConflict)
            && alt.AsSpan().SequenceEqual(late ? "late"u8 : expected.Bytes(FastCopySyntheticSource.DifferentName))
            && copied.AsSpan().SequenceEqual(expected.Bytes(FastCopySyntheticSource.NewName)), "OUTPUT_BYTES");
        if (result.Route == CopyRoute.Strict)
            Check(result is { Conflicts: 1, Selected: 1, HashReads: > 0, StrictPayloads: 2, FastPayloads: 0 }
                && result.Strict is { Outcome: JobOutcome.Verified, Counts: { Copied: 2, Existing: 1 } }, "STRICT_RESULT");
        else
        {
            int wantedSkips = late ? 2 : choice == ScriptedChoice.All ? 0 : 1;
            Check(result is { Conflicts: 2, HashReads: 0, StrictPayloads: 0, StagedUpdates: > 0 } && result.Fast!.Items.Count(row => row.State == FastDownloadLabItemState.SkippedExistingUncompared) == wantedSkips
                && result.Fast.Reason == FastDownloadLabReport.ContentAssurance && result.Selected == (choice == ScriptedChoice.All ? 2 : 1), "FAST_RESULT");
            Check(File.Exists(Path.Combine(result.Destination, "01-existing (2).bin")) == (choice == ScriptedChoice.All), "ALL_NAMES");
        }
    }

    private static string RequireRunRoot()
    {
        DirectoryInfo app = new(AppContext.BaseDirectory);
        DirectoryInfo? run = app.Parent;
        if (app.Name != "app" || run is null || !Guid.TryParseExact(run.Name, "N", out Guid id) || id == Guid.Empty
            || run.Parent?.Name != "fast-copy-ui-2026-11-25" || run.Parent.Parent?.Name != "artifacts" || run.Parent.Parent.Parent is not { } repository
            || !File.Exists(Path.Combine(repository.FullName, "FamilySafeTransfer.slnx"))) throw new IOException("SYNTHETIC_FAST_UI_ROOT_REFUSED");
        for (DirectoryInfo? current = app; current is not null; current = current.Parent)
            if ((current.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0) throw new IOException("SYNTHETIC_FAST_UI_ROOT_REDIRECTED");
        DriveInfo drive = new(Path.GetPathRoot(run.FullName)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS") throw new IOException("SYNTHETIC_FAST_UI_NTFS_REQUIRED");
        return run.FullName;
    }

    private static string FreshChild(string parent, string name)
    {
        if (Path.GetFileName(name) != name || name is "." or "..") throw new IOException("SYNTHETIC_FAST_UI_UNSAFE_LEAF");
        string path = Path.Combine(parent, name);
        if (Path.Exists(path)) throw new IOException("SYNTHETIC_FAST_UI_CASE_ALREADY_EXISTS");
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("SYNTHETIC_FAST_UI_CASE_REDIRECTED");
        return path;
    }

    private static async Task WriteExclusiveAsync(string path, byte[] bytes, CancellationToken token)
    {
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await stream.WriteAsync(bytes, token);
        stream.Flush(flushToDisk: true);
    }

    private static void Check(bool condition, string code) { if (!condition) throw new IOException("SYNTHETIC_FAST_UI_" + code); }
    private static TextBlock Label(string text, FlowDirection direction = FlowDirection.RightToLeft) =>
        new() { Text = text, TextWrapping = TextWrapping.WrapWholeWords, FlowDirection = direction };

    private sealed class InlineProgress<T>(Action<T> observe) : IProgress<T> { public void Report(T value) => observe(value); }
    private sealed record RunResult(CopyRoute Route, string Destination, BatchTransferReport? Strict, FastDownloadLabReport? Fast,
        int Conflicts, int Selected, int HashReads, int StrictPayloads, int FastPayloads, int StagedUpdates);
}
#endif
