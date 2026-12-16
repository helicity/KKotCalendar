using System;
using System.Windows;
using System.Windows.Controls;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Views;

public partial class MonthGridView : UserControl
{
    public MonthGridView()
    {
        InitializeComponent();
    }

    public DateTime? TryGetDateAtScreenPoint(int screenX, int screenY)
    {
        if (!IsVisible)
        {
            return null;
        }

        var count = DayCellsItemsControl.Items.Count;
        var screenPoint = new Point(screenX, screenY);

        for (int i = 0; i < count; i++)
        {
            if (DayCellsItemsControl.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
            {
                continue;
            }

            if (!container.IsVisible || container.ActualWidth <= 0 || container.ActualHeight <= 0)
            {
                continue;
            }

            Point local;
            try
            {
                local = container.PointFromScreen(screenPoint);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            if (local.X >= 0 && local.X < container.ActualWidth &&
                local.Y >= 0 && local.Y < container.ActualHeight &&
                DayCellsItemsControl.Items[i] is DayCellModel cell)
            {
                return cell.Date;
            }
        }

        return null;
    }
}
