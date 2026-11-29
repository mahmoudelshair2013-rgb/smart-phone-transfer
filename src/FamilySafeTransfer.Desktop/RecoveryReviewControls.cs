using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Globalization.NumberFormatting;

namespace FamilySafeTransfer.Desktop;

internal sealed class RecoveryPagedList : Grid
{
    private readonly Func<int, (IReadOnlyList<string> Rows, int Total, int First, int Last, int Pages)> _read;
    private readonly TextBlock _range = RecoveryReviewDialog.Label("");
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.None, MaxHeight = 220, MinHeight = 80 };
    private readonly NumberBox _page = new() { Minimum = 1, Value = 1, MinWidth = 64, MaxWidth = 152,
        HorizontalAlignment = HorizontalAlignment.Stretch, FlowDirection = FlowDirection.LeftToRight,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden };
    private readonly Button _previous = PageButton("\uE76B", L("الصفحة السابقة", "Previous page"));
    private readonly Button _next = PageButton("\uE76C", L("الصفحة التالية", "Next page"));
    private bool _updating;
    private int _pages = 1;
    internal RecoveryPagedList(Func<int, (IReadOnlyList<string>, int, int, int, int)> read,
        string? listName = null)
    {
        _read = read; RowSpacing = 6;
        RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        Children.Add(_range);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
        _list.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Grid navigation = Navigation;
        navigation.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        navigation.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        navigation.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        navigation.Children.Add(_previous); SetColumn(_page, 1); navigation.Children.Add(_page);
        SetColumn(_next, 2); navigation.Children.Add(_next); SetRow(navigation, 1); Children.Add(navigation);
        SetRow(_list, 2); Children.Add(_list);
        _page.Language = IsEnglish ? "en-US" : "ar-EG";
        if (IsEnglish)
            _page.NumberFormatter = new DecimalFormatter(["en-US"], "US")
            { IntegerDigits = 1, FractionDigits = 0, IsGrouped = false, NumeralSystem = "Latn" };
        AutomationProperties.SetName(_page, L("رقم الصفحة", "Page number"));
        AutomationProperties.SetHelpText(_page, L("اكتب رقم صفحة واضغط Enter.", "Enter a page number and press Enter."));
        AutomationProperties.SetLiveSetting(_range, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_list, listName ?? L("مسارات صفحة المراجعة الحالية", "Paths on the current review page"));
        _previous.Click += (_, _) => ShowPage((int)_page.Value - 2);
        _next.Click += (_, _) => ShowPage((int)_page.Value);
        _page.ValueChanged += (_, _) => { if (!_updating && double.IsFinite(_page.Value)) ShowPage((int)_page.Value - 1); };
        ShowPage(0);
    }
    internal Grid Navigation { get; } = new() { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
    internal int DisplayedItems => _list.Items.Count;
    internal string RangeText => _range.Text;
    internal void ShowPage(int page)
    {
        page = Math.Clamp(page, 0, _pages - 1);
        var value = _read(page); _pages = value.Pages;
        _updating = true;
        try
        {
            string previousRange = _range.Text;
            var previouslyFocused = XamlRoot is { } root && IsLoaded ? FocusManager.GetFocusedElement(root) : null;
            _page.Maximum = value.Pages; _page.Value = Math.Max(0, page) + 1;
            _range.Text = value.Total == 0 ? L("لا توجد نتائج.", "No results.")
                : value.Pages == 1 ? L($"النتائج: {value.Total:N0}", $"Results: {value.Total:N0}")
                : L($"النتائج {value.First:N0}–{value.Last:N0} من {value.Total:N0} · صفحة {page + 1:N0}/{value.Pages:N0}",
                    $"Results {value.First:N0}–{value.Last:N0} of {value.Total:N0} · Page {page + 1:N0}/{value.Pages:N0}");
            _list.Items.Clear();
            foreach (string row in value.Rows)
                _list.Items.Add(new TextBlock { Text = row, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                    FlowDirection = FlowDirection.LeftToRight, TextReadingOrder = TextReadingOrder.UseFlowDirection, Margin = new(0, 4, 0, 4) });
            Navigation.Visibility = value.Pages > 1 ? Visibility.Visible : Visibility.Collapsed;
            _previous.IsEnabled = page > 0; _next.IsEnabled = page + 1 < value.Pages;
            if (Navigation.Visibility == Visibility.Visible
                && ((ReferenceEquals(previouslyFocused, _previous) && !_previous.IsEnabled)
                    || (ReferenceEquals(previouslyFocused, _next) && !_next.IsEnabled)))
                _page.Focus(FocusState.Keyboard);
            if (IsLoaded && previousRange != _range.Text && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                FrameworkElementAutomationPeer.CreatePeerForElement(_range)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        finally { _updating = false; }
    }

    private static Button PageButton(string glyph, string name)
    {
        var button = new Button
        {
            MinWidth = 36, MinHeight = 34, VerticalAlignment = VerticalAlignment.Stretch,
            Content = new FontIcon { Glyph = glyph, FontSize = 13, MirroredWhenRightToLeft = true, IsTextScaleFactorEnabled = false },
        };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }
}

internal sealed class RecoveryReviewDialog : ContentDialog
{
    private readonly SavedJobCandidate _candidate;
    private readonly DeviceIdentity? _device;
    private readonly CapabilityProfile _trustedCapabilities;
    private readonly Func<bool> _sessionCurrent;
    private readonly TimeProvider _time;
    internal TextBox WindowsRoot { get; } = PathInput(L("جذر Windows الذي تعتمد فحصه", "Windows root to approve for inspection"));
    internal TextBox AndroidRoot { get; } = PathInput(L("جذر Android الذي تعتمد فحصه", "Android root to approve for inspection"));
    internal ComboBox Direction { get; } = new() { PlaceholderText = L("اختر اتجاه المهمة كما راجعته", "Choose the job direction you reviewed"), HorizontalAlignment = HorizontalAlignment.Stretch };
    internal ComboBox Publication { get; } = new() { PlaceholderText = L("اختر سياسة النشر المسجلة كما راجعتها", "Choose the recorded publication policy you reviewed"), HorizontalAlignment = HorizontalAlignment.Stretch };
    internal CheckBox Confirm { get; } = new() { IsChecked = false, Content = Label(L("راجعت الجهاز والجذور والاتجاه والسياسة وقائمة المسارات. أسمح بقراءتها فقط؛ لا استئناف أو نسخ أو حذف.", "I reviewed the device, roots, direction, policy and path list. I allow reading only; no resume, copy or deletion.")) };
    internal TextBlock Validation { get; } = Label(L("الموافقة غير محددة؛ زر الفحص معطل.", "No approval selected. Inspection is disabled."));
    internal RecoveryPagedList Mappings { get; }
    internal SavedJobInspectionApproval? Approval { get; private set; }

    internal RecoveryReviewDialog(XamlRoot root, SavedJobCandidate candidate, DeviceIdentity? device,
        string independentlySelectedWindowsRoot, string independentlySelectedAndroidRoot, CapabilityProfile trustedCapabilities,
        Func<bool> sessionCurrent, TimeProvider? time = null)
    {
        _candidate = candidate; _device = device; _trustedCapabilities = trustedCapabilities; _sessionCurrent = sessionCurrent; _time = time ?? TimeProvider.System;
        XamlRoot = root; FlowDirection = ReadingDirection; Language = LanguageTag; Title = L("مراجعة فحص المهمة المحفوظة", "Review saved job inspection");
        PrimaryButtonText = L("فحص للقراءة فقط", "Inspect read only"); CloseButtonText = L("إلغاء", "Cancel"); DefaultButton = ContentDialogButton.Close; IsPrimaryButtonEnabled = false;
        AutomationProperties.SetAutomationId(this, "SavedJobReviewDialog");
        WindowsRoot.Text = independentlySelectedWindowsRoot; AndroidRoot.Text = independentlySelectedAndroidRoot;
        Direction.ItemsSource = new[] { L("من الهاتف إلى الكمبيوتر", "Phone to PC"), L("من الكمبيوتر إلى الهاتف", "PC to phone") };
        Publication.ItemsSource = new[] { L("نشر ذري دون استبدال", "Atomic publishing without replacement"), L("إنشاء حصري بموافقة خاصة — قد يظهر نهائي جزئي", "Explicitly approved exclusive creation — a partial final file may appear") };
        AutomationProperties.SetName(Direction, L("اتجاه المهمة المعتمد بصورة مستقلة", "Independently reviewed job direction"));
        AutomationProperties.SetName(Publication, L("سياسة النشر المعتمدة بصورة مستقلة", "Independently reviewed publication policy"));
        SavedJobInspectionPresentation view = new(candidate);
        Mappings = new(page =>
        {
            var value = view.GetMappings(page);
            IReadOnlyList<string> rows = value.Items.Select(row => $"#{row.EntryIndex + 1:N0} • {(row.Kind == TransferEntryKind.File ? L("ملف", "File") : L("مجلد", "Folder"))}\n{row.SourcePath}\n→ {row.DestinationPath}").ToArray();
            return (rows, value.Total, value.FirstDisplayed, value.LastDisplayed, value.PageCount);
        });
        StackPanel body = new() { Spacing = 10 };
        string origin = candidate.ManifestOrigin == SavedManifestOrigin.WindowsAccountBound
            ? L("تعريف المهمة وبصمات المصدر: بصمة محمية بحساب Windows الحالي وطابقت ملف السجل. لا يشمل ذلك نتائج النقل.", "Job definition and source fingerprints: A fingerprint protected by this Windows account matched the log. This does not authenticate transfer results.")
            : L("تعريف المهمة وبصمات المصدر: لا يوجد دليل أصل محمي لهذه القراءة.", "Job definition and source fingerprints: There is no protected origin evidence for this read.");
        body.Children.Add(Label(L($"{origin}\nهذه مراجعة للقراءة فقط، وليست إثباتًا لاكتمال النسخ. لا يبدأ فحص المحتوى إلا بعد موافقتك، ولا استئناف أو حذف.", $"{origin}\nThis is a read-only review, not proof that copying completed. Content is inspected only after your approval. No resume or deletion.")));
        body.Children.Add(Label(L($"الهاتف المسجل: {(candidate.Source.Device ?? candidate.Destination.Device)!.Model} — {(candidate.Source.Device ?? candidate.Destination.Device)!.MaskedSerial}\n{view.FileCount:N0} ملف • {view.DirectoryCount:N0} مجلد\nالمصدر المسجل: {candidate.Source.Root}\nالوجهة المسجلة: {candidate.Destination.Root}", $"Recorded phone: {(candidate.Source.Device ?? candidate.Destination.Device)!.Model} — {(candidate.Source.Device ?? candidate.Destination.Device)!.MaskedSerial}\n{view.FileCount:N0} files • {view.DirectoryCount:N0} folders\nRecorded source: {candidate.Source.Root}\nRecorded destination: {candidate.Destination.Root}")));
        body.Children.Add(new Expander { Header = L("هوية المهمة والقدرات والبصمات — ليست إثبات أصالة", "Job identity, capabilities and fingerprints — not proof of authenticity"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = Label(L($"مهمة: {candidate.Reference.JobId}\nملف القدرات المسجل: {candidate.Capabilities.ProfileVersion}\nبصمة المراجعة: {candidate.ReviewDigest}", $"Job: {candidate.Reference.JobId}\nRecorded capability profile: {candidate.Capabilities.ProfileVersion}\nReview fingerprint: {candidate.ReviewDigest}")), IsExpanded = false });
        body.Children.Add(Label(L("الجذور التالية من اختيارك الحالي، وليست معتمدة تلقائيًا من السجل. صححها بشكل مستقل إن لزم، ثم راجع جميع المسارات المتاحة بالصفحات.", "The roots below come from your current selection, not automatic approval from the log. Correct them independently if needed, then review the available paths across all pages.")));
        body.Children.Add(WindowsRoot); body.Children.Add(AndroidRoot); body.Children.Add(Direction); body.Children.Add(Publication);
        body.Children.Add(Mappings); body.Children.Add(Confirm); body.Children.Add(Validation);
        Content = ScrollBody(body, root);
        WindowsRoot.TextChanged += (_, _) => RefreshValidation(); AndroidRoot.TextChanged += (_, _) => RefreshValidation();
        Direction.SelectionChanged += (_, _) => RefreshValidation(); Publication.SelectionChanged += (_, _) => RefreshValidation();
        Confirm.Checked += (_, _) => RefreshValidation(); Confirm.Unchecked += (_, _) => RefreshValidation();
        PrimaryButtonClick += (_, args) =>
        {
            Approval = null;
            try { Approval = MakeApproval(); }
            catch (Exception exception) when (exception is DomainException or ArgumentException or InvalidOperationException or NotSupportedException)
            { args.Cancel = true; IsPrimaryButtonEnabled = false; Validation.Text = L("لا تطابق المراجعة المستقلة الجهاز أو الجلسة أو الجذور أو السياسة أو القدرات. لم يبدأ فحص المحتوى.", "The independent review does not match the device, session, roots, policy or capabilities. Content inspection did not start."); }
        };
        RefreshValidation();
    }

    internal void RefreshValidation()
    {
        Approval = null;
        try
        {
            if (Confirm.IsChecked != true || Direction.SelectedIndex < 0 || Publication.SelectedIndex < 0)
            { IsPrimaryButtonEnabled = false; Validation.Text = L("اختر الاتجاه والسياسة صراحة، واعتمد نطاق القراءة بعد مراجعته.", "Choose the direction and policy explicitly, and approve the read scope after reviewing it."); return; }
            var choices = ReviewedChoices();
            SavedJobInspectionPresentation.ValidateReviewedCandidate(_candidate, WindowsRoot.Text, AndroidRoot.Text,
                _device!, _trustedCapabilities, choices.Direction, choices.Publication, Confirm.IsChecked == true);
            IsPrimaryButtonEnabled = true; Validation.Text = L("تطابق سياق المراجعة الحالي. الفحص للقراءة فقط، ولا يعني اكتمال نسخ أو صلاحية استئناف.", "The current review context matches. Inspection is read only; it does not prove completion or authorize resume.");
        }
        catch (Exception exception) when (exception is DomainException or ArgumentException or InvalidOperationException or NotSupportedException)
        { IsPrimaryButtonEnabled = false; Validation.Text = L("الجهاز/الجلسة أو أحد الجذور أو السياسة أو القدرات لا يطابق المهمة. لا إعادة ربط أو تخفيف تلقائي.", "The device/session, a root, policy or capabilities do not match the job. No automatic rebinding or relaxation."); }
    }

    internal SavedJobInspectionApproval MakeApproval()
    {
        var choices = ReviewedChoices();
        return SavedJobInspectionPresentation.ApproveReviewedCandidate(_candidate, WindowsRoot.Text, AndroidRoot.Text,
            _device!, _trustedCapabilities, choices.Direction, choices.Publication, Confirm.IsChecked == true, _time.GetUtcNow());
    }

    private (TransferDirection Direction, AndroidPublicationPolicy Publication) ReviewedChoices()
    {
        if (_device is null || !_sessionCurrent()) throw new DomainException("The leased USB session is no longer current.");
        TransferDirection direction = Direction.SelectedIndex switch { 0 => TransferDirection.AndroidToWindows, 1 => TransferDirection.WindowsToAndroid,
            _ => throw new DomainException("An explicit reviewed direction is required.") };
        AndroidPublicationPolicy publication = Publication.SelectedIndex switch { 0 => AndroidPublicationPolicy.AtomicNoReplace,
            1 => AndroidPublicationPolicy.ExplicitExclusiveCreate, _ => throw new DomainException("An explicit publication review is required.") };
        return (direction, publication);
    }

    internal static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private static TextBox PathInput(string name)
    {
        TextBox box = new() { Header = name, FlowDirection = FlowDirection.LeftToRight, TextReadingOrder = TextReadingOrder.UseFlowDirection };
        AutomationProperties.SetName(box, name); return box;
    }
    internal static ScrollViewer ScrollBody(UIElement body, XamlRoot root) => new()
    {
        Content = body, MaxHeight = Math.Max(100, root.Size.Height - 210), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(10, 0, 10, 0),
    };
}

internal sealed class RecoveryCatalogDialog : ContentDialog
{
    private sealed record Choice(SavedJobCatalogEntry Entry)
    {
        public string Label => $"{Entry.JobId.ToString()[..8]} • {Entry.FileCount?.ToString("N0") ?? L("؟", "?")} {L("ملف", "files")} • {Entry.Availability switch
        { SavedJobAvailability.ContentMetadataPresent => L("مرشح للمراجعة فقط", "Review candidate only"), SavedJobAvailability.LegacyMetadataOnly => L("بيانات قديمة بلا بصمات محتوى", "Legacy metadata without content hashes"), _ => L("إصدار غير مدعوم", "Unsupported version") }}";
    }
    private readonly ComboBox _choices = new() { PlaceholderText = L("اختر المهمة صراحة", "Choose a job explicitly"), HorizontalAlignment = HorizontalAlignment.Stretch, DisplayMemberPath = "Label" };
    internal SavedJobReference? Selection => (_choices.SelectedItem as Choice)?.Entry.Reference;
    internal bool PreviousPageRequested { get; private set; }
    internal RecoveryCatalogDialog(XamlRoot root, SavedJobCatalog catalog, bool forReports = false, bool hasPreviousPage = false)
    {
        XamlRoot = root; FlowDirection = ReadingDirection; Language = LanguageTag;
        Title = forReports ? L("التقارير السابقة", "Previous reports") : L("المهام المحفوظة — مراجعة فقط", "Saved jobs — review only");
        PrimaryButtonText = forReports ? L("عرض التقرير", "Show report") : L("فتح المراجعة", "Open review");
        CloseButtonText = L("إغلاق", "Close"); DefaultButton = ContentDialogButton.Close;
        if (forReports && catalog.State == SavedJobCatalogState.Available && catalog.OmittedJobs > 0)
            SecondaryButtonText = L("الصفحة التالية", "Next page");
        IsPrimaryButtonEnabled = false; AutomationProperties.SetName(_choices, L("اختيار مهمة محفوظة للمراجعة فقط", "Select a saved job for review only"));
        _choices.ItemsSource = catalog.Entries.Select(static entry => new Choice(entry)).ToArray();
        TextBlock detail = RecoveryReviewDialog.Label(forReports
            ? L("عرض نتيجة تدقيق تاريخية فقط، دون إعادة فحص أو توصيل الهاتف. المهام غير المكتملة أو القديمة قد لا تملك تقريرًا موثوقًا.", "Shows a historical audit result only. No new inspection or phone connection is needed. Incomplete or older jobs may lack a trusted report.")
            : L("لا يوجد اختيار تلقائي. السجل القديم ليس أمر استئناف أو إثبات أصالة.", "No job is selected automatically. An old log is not a resume command or proof of authenticity."));
        _choices.SelectionChanged += (_, _) =>
        {
            IsPrimaryButtonEnabled = Selection is not null;
            detail.Text = Selection is { } reference ? L($"المهمة: {reference.JobId}\n", $"Job: {reference.JobId}\n") + (forReports
                ? L("سيُقارن التدقيق المحفوظ بشاهده المحلي قبل العرض.", "The saved audit is checked against its local witness before it is shown.")
                : L("ستُراجع الخطة والجهاز والجذور قبل السماح بأي قراءة محتوى.", "The plan, device and roots are reviewed before any content can be read."))
                : L("هذا السجل لا يملك إصدار محتوى قابلًا لهذه المراجعة. لا ترقية أو إصلاح تلقائي.", "This log has no content version supported by this review. No automatic upgrade or repair.");
        };
        StackPanel body = new() { Spacing = 12 };
        body.Children.Add(RecoveryReviewDialog.Label(catalog.State switch
        {
            SavedJobCatalogState.MissingJournal => L("لا يوجد سجل مهام محلي في مسار التطبيق. لم يُنشأ سجل جديد.", "No local job log exists in the app location. A new log was not created."),
            SavedJobCatalogState.MissingSchema => L("السجل لا يحتوي مخطط المهام المطلوب؛ لا نفترض عدم وجود ملفات أو نصلح المخطط تلقائيًا.", "The log lacks the required job schema. We do not assume there are no files or repair it automatically."),
            SavedJobCatalogState.IncompleteSchema => L("مخطط السجل غير مكتمل؛ أُوقف التحميل دون ترقية أو إصلاح.", "The log schema is incomplete. Loading stopped without upgrading or repairing it."),
            _ when forReports => L($"في هذه الصفحة {catalog.Entries.Count:N0} مهمة • بعدها {catalog.OmittedJobs:N0}. الترتيب حسب معرّف المهمة، وليس الزمن.", $"{catalog.Entries.Count:N0} jobs on this page • {catalog.OmittedJobs:N0} follow. Sorted by job ID, not time."),
            _ => L($"المعروض {catalog.Entries.Count:N0} من {catalog.TotalJobs:N0} مهمة. غير المعروض بسبب حد الكتالوج: {catalog.OmittedJobs:N0}. القائمة ليست مرتبة زمنيًا ولا تمثل اكتمال نسخ.", $"Showing {catalog.Entries.Count:N0} of {catalog.TotalJobs:N0} jobs. The catalog limit omits {catalog.OmittedJobs:N0}. The list is not chronological and does not prove copy completion."),
        }));
        body.Children.Add(_choices); body.Children.Add(detail);
        if (forReports && hasPreviousPage)
        {
            Button previous = new() { Content = L("الصفحة السابقة", "Previous page") };
            previous.Click += (_, _) => { PreviousPageRequested = true; Hide(); };
            body.Children.Add(previous);
        }
        Content = RecoveryReviewDialog.ScrollBody(body, root);
    }
}

internal sealed class RecoveryObservationsDialog : ContentDialog
{
    internal RecoveryPagedList Observations { get; }
    internal RecoveryObservationsDialog(XamlRoot root, SavedJobObservationPresentation view)
    {
        XamlRoot = root; FlowDirection = ReadingDirection; Language = LanguageTag; Title = L("ملاحظات فحص المهمة — ليست إتمام نسخ", "Job inspection observations — not copy completion");
        CloseButtonText = L("إغلاق", "Close"); DefaultButton = ContentDialogButton.Close; IsPrimaryButtonEnabled = false;
        SavedJobInspectionCounts c = view.Counts;
        StackPanel body = new() { Spacing = 10 };
        body.Children.Add(RecoveryReviewDialog.Label(L("هذه ملاحظات قراءة فقط. اكتمال جمعها لا يعني تطابق كل الملفات أو ثبات هويتها بعد القراءة، ولا يسمح بالاستئناف أو النسخ أو الحذف.", "These are read-only observations. Collecting them does not prove all files match or retain their identity after reading, and does not allow resume, copy or deletion.")));
        body.Children.Add(RecoveryReviewDialog.Label(DescribeNativeProbe(view)));
        int probeIndex = 0;
        foreach (SavedJobNativeProbeRow row in view.NativeProbeRows)
        {
            string role = IsEnglish ? (probeIndex == 0 ? "First probe file" : "Second probe file") : row.Role;
            string description = IsEnglish ? DescribeNativeProbePresence(row.Presence) : row.Description;
            body.Children.Add(RecoveryReviewDialog.Label($"{role}: {description}"));
            TextBlock path = RecoveryReviewDialog.Label(row.Path);
            path.Name = probeIndex++ == 0 ? "NativeProbeFirstPath" : "NativeProbeFinalPath";
            path.FlowDirection = FlowDirection.LeftToRight; path.TextReadingOrder = TextReadingOrder.UseFlowDirection;
            body.Children.Add(path);
        }
        body.Children.Add(RecoveryReviewDialog.Label(string.Join("\n", new[]
        {
            L($"{c.Files:N0} ملف • {c.Directories:N0} مجلد", $"{c.Files:N0} files • {c.Directories:N0} folders"),
            L($"جمع الملاحظات: {(view.Status == ReadOnlyReconciliationStatus.ObservationsCompleted ? L("انتهى", "Complete") : L("غير مكتمل", "Incomplete"))}", $"Observations: {(view.Status == ReadOnlyReconciliationStatus.ObservationsCompleted ? L("انتهى", "Complete") : L("غير مكتمل", "Incomplete"))}"),
            L($"ثبات السجل بين القراءتين: {(view.LedgerStable ? L("لم يُرصد تغير", "No change observed") : L("تغير أو لم يكتمل", "Changed or not completed"))}", $"Log stability across both reads: {(view.LedgerStable ? L("لم يُرصد تغير", "No change observed") : L("تغير أو لم يكتمل", "Changed or not completed"))}"),
            L($"تطابق نطاق المصدر مع الخطة: {(view.SourceScopeMatchesPlan ? L("متطابق وقت الفحص", "Matched when checked") : L("غير متطابق أو غير مكتمل", "Different or incomplete"))}", $"Source scope against the plan: {(view.SourceScopeMatchesPlan ? L("متطابق وقت الفحص", "Matched when checked") : L("غير متطابق أو غير مكتمل", "Different or incomplete"))}"),
            L($"المصدر مطابق للبصمة: {c.SourceMatches:N0} ملف • الوجهة مطابقة: {c.FinalMatches:N0} ملف", $"Source fingerprint matches: {c.SourceMatches:N0} files • Destination matches: {c.FinalMatches:N0} files"),
            L($"عناصر غير موجودة بالمصدر: {c.SourceMissing:N0} • بالوجهة: {c.FinalMissing:N0}", $"Missing at source: {c.SourceMissing:N0} • At destination: {c.FinalMissing:N0}"),
            L($"محتوى مختلف بالمصدر: {c.SourceDifferent:N0} • بالوجهة: {c.FinalDifferent:N0}", $"Different content at source: {c.SourceDifferent:N0} • At destination: {c.FinalDifferent:N0}"),
            L($"أجسام تعذرت قراءتها: {c.UnreadableObjects:N0} • غير مدعومة: {c.UnsupportedObjects:N0} • نوع مختلف: {c.WrongTypeObjects:N0}", $"Unreadable objects: {c.UnreadableObjects:N0} • Unsupported: {c.UnsupportedObjects:N0} • Wrong type: {c.WrongTypeObjects:N0}"),
            L($"نوايا عنصر غير محسومة: {c.PendingCheckpoints:N0} • أدلة نشر غير محسومة: {c.PendingPublications:N0}", $"Unresolved item intents: {c.PendingCheckpoints:N0} • Unresolved publication evidence: {c.PendingPublications:N0}"),
            L($"وجود مؤقت ونهائي معًا: {c.BothStageAndFinal:N0} • نهائي بلا نتيجة نشر مسجلة: {c.FinalWithoutRecordedPublication:N0}", $"Both staged and final files present: {c.BothStageAndFinal:N0} • Final with no recorded publication result: {c.FinalWithoutRecordedPublication:N0}"),
            L("العدادات ملاحظات قد تتداخل؛ لا تُجمع كعدد ملفات فريد.", "Observations may overlap. These counts cannot be added as a unique file total."),
        })));
        Observations = new(page =>
        {
            var value = view.GetObservations(page);
            IReadOnlyList<string> rows = value.Items.Select(row =>
            {
                string source = State(row.SourceState);
                string final = State(row.FinalState);
                string stage = row.StageState is { } observed ? State(observed) : L("لا يوجد رصد مسجل", "No recorded observation");
                return $"#{row.EntryIndex + 1:N0}\n{row.SourcePath}\n→ {row.DestinationPath}\n"
                    + L($"المصدر: {source} • الوجهة: {final} • المؤقت: {stage}", $"Source: {source} • Destination: {final} • Staging: {stage}");
            }).ToArray();
            return (rows, value.Total, value.FirstDisplayed, value.LastDisplayed, value.PageCount);
        });
        body.Children.Add(Observations); Content = RecoveryReviewDialog.ScrollBody(body, root);
    }

    private static string DescribeNativeProbe(SavedJobObservationPresentation view) =>
        !IsEnglish ? view.NativeProbeDescription : view.NativeProbeCoverage switch
        {
            NativeProbeArtifactCoverage.NotApplicable => "No Android publication probe applies to this destination.",
            NativeProbeArtifactCoverage.NoExactNamesRecorded => "No exact probe names were logged. We did not assume there were no remnants.",
            _ => "Only the named publication probe was observed. Contents were not read. This proves neither ownership nor past success and does not allow cleanup. "
                + (view.RecordedNativeProbeActionConfirmed ? "The previous confirmation is historical and is not renewed."
                    : "The recorded probe intent is still unconfirmed."),
        };

    private static string DescribeNativeProbePresence(NativeProbeArtifactPresence presence) => presence switch
    {
        NativeProbeArtifactPresence.Missing => "Missing when observed — does not prove past success",
        NativeProbeArtifactPresence.FileContentNotRead => "File present — its content was not read",
        NativeProbeArtifactPresence.Directory => "Folder present instead of a probe file",
        NativeProbeArtifactPresence.Unsupported => "Unsupported type — not accepted",
        _ => "Could not observe — absence was not assumed",
    };

    private static string State(ReconciledContentState value) => value switch
    {
        ReconciledContentState.Missing => L("غير موجود وقت الرصد", "Missing when observed"), ReconciledContentState.MatchesAnchor => L("مطابق للبصمة وقت القراءة", "Matched the fingerprint when read"),
        ReconciledContentState.DiffersFromAnchor => L("المحتوى مختلف", "Content differs"), ReconciledContentState.DirectoryPresent => L("مجلد موجود", "Folder present"),
        ReconciledContentState.WrongType => L("النوع مختلف", "Type differs"), ReconciledContentState.Unsupported => L("نوع غير مدعوم", "Unsupported type"),
        ReconciledContentState.Unreadable => L("تعذرت القراءة", "Could not read"), _ => L("غير معروف — لا اعتماد", "Unknown — not accepted"),
    };
}
