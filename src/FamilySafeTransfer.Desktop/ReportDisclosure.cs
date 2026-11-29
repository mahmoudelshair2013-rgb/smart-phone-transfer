using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace FamilySafeTransfer.Desktop;

/// <summary>Keep the summary short and defer creating the paged detail controls until requested.</summary>
internal static class ReportDisclosure
{
    internal static ScrollViewer CreateBody(StackPanel body, XamlRoot root)
    {
        ScrollViewer scroll = RecoveryReviewDialog.ScrollBody(body, root);
        void Fit()
        {
            body.Width = Math.Clamp(root.Size.Width - 118, 200, 442);
            scroll.MaxHeight = Math.Clamp(root.Size.Height - 158, 98, 590);
        }
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Fit();
        scroll.Loaded += (_, _) => { root.Changed -= RootChanged; root.Changed += RootChanged; Fit(); };
        scroll.Unloaded += (_, _) => root.Changed -= RootChanged;
        Fit();
        return scroll;
    }

    internal static Expander Create(string heading, Func<UIElement> build)
    {
        Expander section = new()
        {
            Header = new TextBlock { Text = heading, TextWrapping = TextWrapping.WrapWholeWords },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(section, heading);
        section.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (sender, _) =>
        {
            if (sender is Expander { IsExpanded: true, Content: null } expanded)
                expanded.Content = build();
        });
        return section;
    }
}
