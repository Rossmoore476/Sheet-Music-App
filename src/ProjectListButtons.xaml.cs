using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;

namespace Sheet_Music_App
{
    /// <summary>
    /// Reset, Filter by and Sort by for the projects the navigation lists (see the XAML). They change
    /// ProjectListOptions, which Home shares, and follow it however it's changed.
    /// </summary>
    public sealed partial class ProjectListButtons : UserControl
    {
        public ProjectListButtons()
        {
            InitializeComponent();
            Update();
            // Only while on screen (ProjectListOptions lasts as long as the app).
            Loaded += (_, _) =>
            {
                ProjectListOptions.Changed -= Options_Changed;
                ProjectListOptions.Changed += Options_Changed;
                Update();
            };
            Unloaded += (_, _) => ProjectListOptions.Changed -= Options_Changed;
        }

        private void Options_Changed(object? sender, EventArgs e) => Update();

        /// <summary>
        /// Filter by and Sort by in the accent colour when they're not the default, and saying what they're set to
        /// (their tooltips). Reset while either isn't the default, as on Home.
        /// </summary>
        private void Update()
        {
            ResetButton.Visibility = ProjectListOptions.IsDefault ? Visibility.Collapsed : Visibility.Visible;
            Show(FilterButton, FilterMenu, "Filter by", ProjectListOptions.Filter.ToString(),
                ProjectListOptions.Filter != ProjectListOptions.DefaultFilter);
            Show(SortButton, SortMenu, "Sort by", ProjectListOptions.Sort.ToString(),
                ProjectListOptions.Sort != ProjectListOptions.DefaultSort);

            void Show(Button button, MenuFlyout menu, string label, string tag, bool changed)
            {
                var style = (Style)Resources[changed ? "ProjectListAccentButtonStyle" : "ProjectListButtonStyle"];
                if (!ReferenceEquals(button.Style, style)) button.Style = style;
                var choice = menu.Items.OfType<RadioMenuFlyoutItem>().FirstOrDefault(item => item.Tag as string == tag)?.Text;
                ToolTipService.SetToolTip(button, $"{label}: {choice}");
            }
        }

        /// <summary>Filter by's or Sort by's menu opening: the choice it's set to is checked.</summary>
        private void Menu_Opening(object sender, object e)
        {
            var menu = (MenuFlyout)sender;
            var tag = menu == FilterMenu ? ProjectListOptions.Filter.ToString() : ProjectListOptions.Sort.ToString();
            foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>()) item.IsChecked = item.Tag as string == tag;
        }

        private void FilterItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string tag && Enum.TryParse<HomeFilter>(tag, out var filter))
            {
                ProjectListOptions.Choose(filter: filter);
            }
        }

        private void SortItem_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is string tag && Enum.TryParse<HomeSort>(tag, out var sort))
            {
                ProjectListOptions.Choose(sort: sort);
            }
        }

        /// <summary>Reset: all projects, the most recently opened first (as Home's Reset).</summary>
        private void ResetButton_Click(object sender, RoutedEventArgs e) => ProjectListOptions.Reset();
    }
}
