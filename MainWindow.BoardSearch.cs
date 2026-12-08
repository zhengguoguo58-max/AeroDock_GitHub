using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace GlassDock;

public partial class MainWindow
{
    private string boardSearchKeyword = "";

    private void BoardSearchBox_TextChanged(
        object sender,
        TextChangedEventArgs e)
    {
        string text =
            BoardSearchBox?.Text ?? "";

        boardSearchKeyword =
            text.Trim();

        bool hasText =
            text.Length > 0;

        if(BoardSearchPlaceholder != null)
        {
            BoardSearchPlaceholder.Visibility =
                hasText
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        if(BoardSearchClearButton != null)
        {
            BoardSearchClearButton.Visibility =
                hasText
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        ApplyBoardSearchFilter();
    }

    private void BoardSearchClearButton_Click(
        object sender,
        MouseButtonEventArgs e)
    {
        e.Handled = true;

        ResetBoardSearch();

        BoardSearchBox?.Focus();
    }

    private void ResetBoardSearch()
    {
        boardSearchKeyword = "";

        if(BoardSearchBox != null &&
           BoardSearchBox.Text.Length > 0)
        {
            BoardSearchBox.Text = "";
        }
        else
        {
            if(BoardSearchPlaceholder != null)
                BoardSearchPlaceholder.Visibility = Visibility.Visible;

            if(BoardSearchClearButton != null)
                BoardSearchClearButton.Visibility = Visibility.Collapsed;

            ApplyBoardSearchFilter();
        }
    }

    private void ApplyBoardSearchFilter()
    {
        try
        {
            ICollectionView? view =
                CollectionViewSource.GetDefaultView(boardApps);

            if(view == null)
                return;

            if(string.IsNullOrEmpty(boardSearchKeyword))
            {
                view.Filter = null;
            }
            else
            {
                string keyword = boardSearchKeyword;

                view.Filter = obj =>
                {
                    if(obj is not AppItem item)
                        return false;

                    if(!string.IsNullOrEmpty(item.Name) &&
                       item.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;

                    if(!string.IsNullOrEmpty(item.LaunchPath) &&
                       item.LaunchPath.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;

                    return false;
                };
            }

            view.Refresh();

            BoardScroll?.ScrollToTop();

            UpdateBoardPaging();
        }
        catch
        {
        }
    }
}
