using System.Windows;
using KKotCalendarWidget.ViewModels;

namespace KKotCalendarWidget.Views;

public partial class EventEditorWindow : Window
{
    public EventEditorWindow(EventEditorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        viewModel.SavedAndShouldClose += (_, _) =>
        {
            if (IsLoaded)
            {
                DialogResult = true;
                Close();
            }
        };

        Loaded += async (_, _) => await viewModel.LoadEventsAsync();
    }
}
