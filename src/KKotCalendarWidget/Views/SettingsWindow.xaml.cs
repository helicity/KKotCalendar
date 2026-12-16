using System.Windows;
using KKotCalendarWidget.ViewModels;

namespace KKotCalendarWidget.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        viewModel.SettingsSaved += (_, _) =>
        {
            if (IsLoaded)
            {
                DialogResult = true;
                Close();
            }
        };
    }
}
