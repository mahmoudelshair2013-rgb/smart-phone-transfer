using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private async Task<BatchTransferPlan?> ReviewCopyPlanAsync(BatchTransferCoordinator coordinator,
        BatchTransferPlan original,
        IProgress<BatchTransferProgress> progress, CancellationToken token)
    {
        BatchTransferPlan batch = original;
        BatchConflictReview? review = null;
        int[] selected = [];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            (ContentDialog preview, CheckBox? exclusiveApproval) = CreateCopyPlanPreview(batch, review, selected);
            ContentDialogResult choice = await ShowRecoveryDialogAsync(preview, token);
            if (choice == ContentDialogResult.Primary)
                return exclusiveApproval?.IsChecked == true
                    ? BatchTransferCoordinator.WithExplicitExclusivePublication(batch) : batch;
            if (choice != ContentDialogResult.Secondary) return null;

            if (review is null)
            {
                ShowStatus(P("مراجعة أسماء الوجهة…", "Reviewing destination names…"), P("نقرأ الملفات الموجودة فقط عند التعارض. لا كتابة قبل الموافقة على الخطة.", "Existing files are read only for name conflicts. Nothing is written before you approve the plan."));
                review = await Task.Run(async () => await coordinator.ReviewFileConflictsAsync(original, progress, token), token);
            }
            if (review.Conflicts.Count == 0) continue;
            int[]? choices = await ChooseConflictNamesAsync(review, selected, token);
            if (choices is null) continue;
            selected = choices;
            batch = BatchTransferCoordinator.WithKeepBothChoices(review, selected);
        }
    }

    private (ContentDialog Dialog, CheckBox? ExclusiveApproval) CreateCopyPlanPreview(
        BatchTransferPlan batch, BatchConflictReview? review, IReadOnlyList<int> selected)
    {
        const int previewLimit = 12;
        TransferPlan plan = batch.Plan;
        CopyModeOffer.Ordinary(plan.Direction).RequireApprovedPlan(VerificationPolicy.StrictSha256, plan);
        bool download = plan.Direction == TransferDirection.AndroidToWindows;
        DeviceIdentity device = (download ? plan.Source : plan.Destination).Device
            ?? throw new DomainException("COPY_PREVIEW_DEVICE_MISSING");
        StackPanel content = new() { Spacing = 10 };
        content.Children.Add(CopyReviewText(L($"هاتف USB: {device.Model} — {device.MaskedSerial}", $"USB phone: {device.Model} — {device.MaskedSerial}")));
        AddCopyReviewSection(content, download ? L("المصدر · الهاتف", "Source · Phone") : L("المصدر · هذا الكمبيوتر", "Source · This PC"), CopyReviewPath(plan.Source.Root));
        AddCopyReviewSection(content, download ? L("الوجهة · هذا الكمبيوتر", "Destination · This PC") : L("الوجهة · الهاتف", "Destination · Phone"), CopyReviewPath(plan.Destination.Root));
        content.Children.Add(CopyReviewText(L($"{batch.TotalFiles:N0} ملف • {batch.TotalDirectories:N0} مجلد • {BatchSizeText.Format(batch.TotalBytes)}", $"{batch.TotalFiles:N0} files • {batch.TotalDirectories:N0} folders • {BatchSizeText.Format(batch.TotalBytes)}")));
        AddCopyReviewSection(content, L("النسخ الموثّق · SHA-256", "Verified copy · SHA-256"), CopyReviewText(
            L("إذا وُجد ملف بالاسم والمسار نفسيهما، نقارن الحجم وبصمة المحتوى. المطابق لا يُنسخ من جديد؛ والمختلف لا يُستبدل. يمكنك الاحتفاظ بالنسختين باسم جديد. لا حذف للأصول.", "If a file already exists at the same path, we compare its size and content hash. Matches are not copied again. Differences are never overwritten; you can keep both under different names. Originals are kept.")));

        if (review is not null)
            AddCopyReviewSection(content, L("مراجعة الأسماء", "Review names"), CopyReviewText(review.Conflicts.Count == 0
                ? L("لم نجد ملفات عادية مختلفة لها الاسم نفسه وقت الفحص.", "No regular files had the same name with different contents when checked.")
                : L($"{selected.Count:N0} من {review.Conflicts.Count:N0} للاحتفاظ بنسختين. الباقي يُتخطّى إذا اختلف المحتوى.", $"Keep both for {selected.Count:N0} of {review.Conflicts.Count:N0} conflicts. Other files are skipped if the contents differ.")));
        if (review is not null && selected.Count > 0)
        {
            HashSet<int> renamed = selected.ToHashSet();
            foreach (BatchFileConflict conflict in review.Conflicts.Where(row => renamed.Contains(row.EntryIndex)))
                content.Children.Add(CopyReviewPath($"{conflict.OriginalRelativePath}\n→ {conflict.AlternateRelativePath}"));
        }

        CheckBox? exclusiveApproval = null;
        if (!download)
        {
            AddCopyReviewSection(content, L("كيف يظهر الملف على الهاتف؟", "When will the file appear on the phone?"), CopyReviewText(
                L("افتراضيًا يظهر بالاسم النهائي بعد اكتمال النسخ والتحقق. إذا لم يدعم التخزين هذه الطريقة، يتوقف النسخ ولا يبدّلها تلقائيًا.", "By default, the final name appears after copying and verification. If storage does not support this, the copy stops rather than changing policy automatically.")));
            exclusiveApproval = new CheckBox
            {
                Name = "CopyReviewExclusiveApproval",
                IsChecked = false,
                Content = CopyReviewText(L("أوافق لهذه المهمة فقط على الإنشاء الحصري. الملف يظهر أثناء الكتابة؛ لو انقطع الاتصال قد يبقى ملف غير مكتمل. لا استبدال.", "Allow exclusive creation for this job only. The file appears as it is written. A disconnection may leave an incomplete file. Existing files are not replaced.")),
            };
            AutomationProperties.SetName(exclusiveApproval, L("أوافق على الإنشاء الحصري لهذه المهمة فقط؛ الانقطاع قد يترك ملفًا غير مكتمل.", "Allow exclusive creation for this job only. A disconnection may leave an incomplete file."));
            content.Children.Add(exclusiveApproval);
        }

        int entries = plan.Entries.Count;
        string maps = string.Join("\n", plan.Entries.Take(previewLimit).Select(static entry => entry.DestinationRelativePath.Value));
        AddCopyReviewSection(content,
            entries > previewLimit ? L($"أول {previewLimit:N0} مسارًا في الوجهة من أصل {entries:N0}", $"First {previewLimit:N0} of {entries:N0} destination paths") : L($"المسارات في الوجهة · {entries:N0}", $"Destination paths · {entries:N0}"),
            CopyReviewPath(maps));
        return (new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            FlowDirection = ReadingDirection,
            Title = download ? L("مراجعة النسخ إلى الكمبيوتر", "Review copy to PC") : L("مراجعة النسخ إلى الهاتف", "Review copy to phone"),
            Content = CopyReviewScroll(content),
            PrimaryButtonText = L("ابدأ النسخ", "Start copy"),
            SecondaryButtonText = review is null && batch.TotalFiles > 0 ? L("راجع الأسماء", "Review names") :
                review is { Conflicts.Count: > 0 } ? L("عدّل الأسماء", "Edit name choices") : string.Empty,
            CloseButtonText = L("إلغاء", "Cancel"),
            DefaultButton = ContentDialogButton.Close,
        }, exclusiveApproval);
    }

    private static void AddCopyReviewSection(StackPanel parent, string title, TextBlock text)
    {
        TextBlock heading = CopyReviewText(title);
        heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        parent.Children.Add(new StackPanel { Spacing = 2, Children = { heading, text } });
    }

    private static TextBlock CopyReviewPath(string value)
    {
        TextBlock text = CopyReviewText(value, FlowDirection.LeftToRight);
        text.IsTextSelectionEnabled = true;
        return text;
    }

    private async Task<int[]?> ChooseConflictNamesAsync(BatchConflictReview review, int[] prior, CancellationToken token)
    {
        var dialog = new ConflictReviewDialog(RootGrid.XamlRoot, review.Conflicts, prior,
            ConflictReviewBasis.DifferentContent, L("متابعة المراجعة", "Continue review"));
        return dialog.ChoicesFor(await ShowRecoveryDialogAsync(dialog, token));
    }

    private ScrollViewer CopyReviewScroll(StackPanel content)
    {
        ScrollViewer scroll = new()
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        void Resize() => scroll.MaxHeight = Math.Clamp(RootGrid.ActualHeight - 240, 72, 540);
        void OnRootSizeChanged(object sender, SizeChangedEventArgs args) => Resize();
        scroll.Loaded += (_, _) => { RootGrid.SizeChanged -= OnRootSizeChanged; RootGrid.SizeChanged += OnRootSizeChanged; Resize(); };
        scroll.Unloaded += (_, _) => RootGrid.SizeChanged -= OnRootSizeChanged;
        Resize();
        return scroll;
    }

    private static TextBlock CopyReviewText(string value, FlowDirection? direction = null) => new()
    {
        Text = value,
        TextWrapping = TextWrapping.Wrap,
        FlowDirection = direction ?? ReadingDirection,
        MaxWidth = 440,
    };
}
