using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

public sealed partial class MainWindow
{
    private static string CopyModeLabel(VerificationPolicy policy) => policy switch
    {
        VerificationPolicy.StrictSha256 => L("النسخ الموثّق · SHA-256", "Verified copy · SHA-256"),
        VerificationPolicy.ExplicitSizeOnlyUnverified => L("النسخ السريع · فحص الطول فقط", "Fast copy · Length check only"),
        _ => throw new DomainException("COPY_OFFER_MODE_NOT_AVAILABLE"),
    };

    private static (RadioButton Full, RadioButton Quick) AppendCopyModeOptions(StackPanel body, CopyModeOffer offer)
    {
        RadioButton full = CreateChoice(VerificationPolicy.StrictSha256,
            L("يطابق بصمة المحتوى عند نفس الاسم والمسار ولا يعيد نسخ المطابق. متاح في الاتجاهين.",
                "Checks content at the same name and path and does not copy matches again. Available in both directions."));
        RadioButton quick = CreateChoice(VerificationPolicy.ExplicitSizeOnlyUnverified,
            L("من الهاتف إلى الكمبيوتر فقط. يفحص الطول دون مقارنة المحتوى؛ تخطّي اسم موجود لا يعني أنه مطابق.",
                "Phone to PC only. Checks length without comparing content; skipping an occupied name does not mean it matches."));
        quick.IsEnabled = offer.CanSelectLengthOnly;
        body.Children.Add(full);
        body.Children.Add(quick);
        full.IsChecked = offer.Default == VerificationPolicy.StrictSha256;
        quick.IsChecked = false;
        return (full, quick);

        static RadioButton CreateChoice(VerificationPolicy policy, string details)
        {
            string title = CopyModeLabel(policy);
            StackPanel content = new() { Spacing = 1 };
            content.Children.Add(BatchReportDialog.Heading(title, 14));
            TextBlock description = CopyReviewText(details);
            description.FontSize = 12;
            content.Children.Add(description);
            // Unnamed WinUI radio groups are scoped to their common parent, not to other dialogs.
            RadioButton choice = new() { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(choice, title);
            AutomationProperties.SetHelpText(choice, details);
            return choice;
        }
    }

    private static VerificationPolicy ConfirmCopyMode(CopyModeOffer offer, bool fullChecked, bool quickChecked)
    {
        if (fullChecked == quickChecked) throw new DomainException("COPY_OFFER_EXACTLY_ONE_MODE_REQUIRED");
        return offer.ConfirmSelection(quickChecked ? VerificationPolicy.ExplicitSizeOnlyUnverified : VerificationPolicy.StrictSha256);
    }
}
