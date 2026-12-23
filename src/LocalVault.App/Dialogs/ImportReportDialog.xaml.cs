using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LocalVault.App.Localization;
using LocalVault.Core.Import;
using LocalVault.Core.Models;
using Wpf.Ui.Controls;

namespace LocalVault.App.Dialogs;

public partial class ImportReportDialog : Window
{
    public bool RequestedOpenDuplicates { get; private set; }

    public ImportReportDialog(QueuedImportTask task)
    {
        InitializeComponent();
        Populate(task.Title, task.Status, task.Report, task.ErrorMessage);
    }

    public ImportReportDialog(ImportJob job, string displayTitle)
    {
        InitializeComponent();
        var report = new ImportReport
        {
            TotalSourceMediaFiles = job.TotalFiles,
            ImportedCount = job.ImportedCount,
            DuplicatePendingCount = job.DuplicateCount,
            FailedCount = job.FailedCount,
            DeferredMetadataMatchedCount = job.DeferredMetadataMatchedCount
        };
        var status = job.Status switch
        {
            "completed" => job.DuplicateCount > 0 ? QueueTaskStatus.CompletedWithWarnings : QueueTaskStatus.Completed,
            "completed_with_errors" => QueueTaskStatus.CompletedWithWarnings,
            "paused" => QueueTaskStatus.Paused,
            "failed" => QueueTaskStatus.Failed,
            "running" => QueueTaskStatus.Running,
            _ => QueueTaskStatus.Completed
        };
        Populate(displayTitle, status, report, null);
    }

    private void Populate(string title, QueueTaskStatus status, ImportReport? report, string? errorMessage)
    {
        DialogTitleText.Text = Strings.T("Báo cáo đối soát Import", "Import Reconciliation Report");
        BatchNameText.Text = title;
        TotalProcessedLabelText.Text = Strings.T("Tổng tệp hợp lệ đã xử lý", "Total valid files processed");
        TotalProcessedUnitText.Text = Strings.T(" tệp", " files");
        BtnClose.Content = Strings.T("Đóng", "Close");

        bool hasError = status == QueueTaskStatus.Failed || (report?.FailedCount ?? 0) > 0;
        bool hasWarning = status == QueueTaskStatus.CompletedWithWarnings
                          || (report?.RejectedInvalidCount ?? 0) > 0
                          || (report?.AmbiguousMetadataCount ?? 0) > 0;

        if (hasError)
        {
            StatusPillText.Text = Strings.T("Có lỗi", "Failed");
            StatusPillBorder.Background = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            HeaderIconRing.BorderBrush = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            HeaderIconSymbol.Symbol = SymbolRegular.ErrorCircle24;
            HeaderIconSymbol.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        }
        else if (hasWarning)
        {
            StatusPillText.Text = Strings.T("Hoàn tất • Có cảnh báo", "Done with warnings");
            StatusPillBorder.Background = new SolidColorBrush(Color.FromRgb(254, 243, 199));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
        }
        else if (status == QueueTaskStatus.Cancelled)
        {
            StatusPillText.Text = Strings.T("Đã hủy", "Cancelled");
            StatusPillBorder.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        }
        else
        {
            StatusPillText.Text = Strings.T("Hoàn tất", "Completed");
            StatusPillBorder.Background = new SolidColorBrush(Color.FromRgb(220, 252, 231));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
        }

        if (report is { } r)
        {
            TotalProcessedCountText.Text = r.TotalSourceMediaFiles.ToString("N0");

            ImportedCountText.Text = r.ImportedCount.ToString("N0");
            ImportedPillText.Text = $"+{r.ImportedCount}";
            ImportedPill.Visibility = r.ImportedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            DuplicateCountText.Text = r.DuplicatePendingCount.ToString("N0");
            DuplicatePillText.Text = r.DuplicatePendingCount.ToString("N0");
            DuplicatePill.Visibility = r.DuplicatePendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            DeferredMatchedText.Text = r.DeferredMetadataMatchedCount.ToString("N0");
            DeferredStoredText.Text = r.DeferredMetadataStoredCount.ToString("N0");
            AmbiguousCountText.Text = r.AmbiguousMetadataCount.ToString("N0");

            FailedCountText.Text = r.FailedCount.ToString("N0");
            FailedPillText.Text = r.FailedCount.ToString("N0");
            if (r.FailedCount > 0)
            {
                FailedPill.Background = new SolidColorBrush(Color.FromRgb(254, 226, 226));
                FailedPillText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            }
            else
            {
                FailedPill.Background = new SolidColorBrush(Color.FromRgb(220, 252, 231));
                FailedPillText.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            }

            if (r.RejectedInvalidCount > 0)
            {
                RejectedSummaryRow.Visibility = Visibility.Visible;
                RejectedCountText.Text = r.RejectedInvalidCount.ToString("N0");
                RejectedPillText.Text = r.RejectedInvalidCount.ToString("N0");
            }

            if (r.DuplicatePendingCount > 0)
            {
                BtnOpenDuplicates.Visibility = Visibility.Visible;
            }

            var detailLines = new List<string>();
            if (r.Warnings.Count > 0)
            {
                detailLines.Add(Strings.T("Chi tiết kiểm duyệt / cảnh báo:", "Validation / warnings:"));
                foreach (var w in r.Warnings.Take(12))
                    detailLines.Add($"• {w}");
                if (r.Warnings.Count > 12)
                    detailLines.Add($"... (+{r.Warnings.Count - 12} mục khác)");
            }
            if (r.Errors.Count > 0)
            {
                if (detailLines.Count > 0) detailLines.Add(string.Empty);
                detailLines.Add(Strings.T("Chi tiết lỗi:", "Error details:"));
                foreach (var err in r.Errors.Take(10))
                    detailLines.Add($"• {err}");
            }

            if (detailLines.Count > 0)
            {
                DetailsText.Text = string.Join("\n", detailLines);
                DetailsBox.Visibility = Visibility.Visible;
            }
        }
        else if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            TotalProcessedCountText.Text = "0";
            ImportedPill.Visibility = Visibility.Collapsed;
            DuplicatePill.Visibility = Visibility.Collapsed;
            FailedCountText.Text = "1";
            FailedPillText.Text = "1";
            FailedPill.Background = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            FailedPillText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));

            DetailsBox.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242));
            DetailsBox.BorderBrush = new SolidColorBrush(Color.FromRgb(254, 202, 202));
            DetailsText.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            DetailsText.Text = errorMessage;
            DetailsBox.Visibility = Visibility.Visible;
        }
    }

    private void CardHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Enter)
        {
            DialogResult = true;
            Close();
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnOpenDuplicatesClick(object sender, RoutedEventArgs e)
    {
        RequestedOpenDuplicates = true;
        DialogResult = true;
        Close();
    }
}
