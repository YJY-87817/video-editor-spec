using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using VideoEditor.App.Preview;
using VideoEditor.Core.Export;
using VideoEditor.Core.Ffmpeg;
using VideoEditor.Core.Models;
using VideoEditor.Core.Playback;
using VideoEditor.Core.Editing;

namespace VideoEditor.App;

public partial class MainWindow
{
    // ---- 入出點 ----

    private void OnMarkIn(object sender, RoutedEventArgs e) => MarkIn();
    private void OnMarkOut(object sender, RoutedEventArgs e) => MarkOut();

    private void MarkIn()
    {
        if (_engine == null || _selectedMedia == null || IsTimelinePreview || RejectStillMark()) return;
        _points.SetIn(InOutPoints.Snap(_engine.Position, _selectedMedia.Info));
        UpdateMarks();
    }

    private void MarkOut()
    {
        if (_engine == null || _selectedMedia == null || IsTimelinePreview || RejectStillMark()) return;
        _points.SetOut(InOutPoints.Snap(_engine.Position, _selectedMedia.Info));
        UpdateMarks();
    }

    /// <summary>圖片沒有入出點：按 I／O 時只提示，回傳 true 表示已擋下。</summary>
    private bool RejectStillMark()
    {
        if (_selectedMedia?.Info.IsStill != true) return false;
        ShowStatus($"圖片沒有入點與出點，加入時間軸固定 {Timeline.StillClipDuration:0} 秒，之後可拖曳兩端調整長度。", StatusKind.Warning);
        return true;
    }

    /// <summary>入點、出點的文字（點一下可以輸入時間）；圖片只顯示加入後的長度。</summary>
    private void UpdateMarks()
    {
        var marks = _selectedMedia is { Info.IsStill: false } && !IsTimelinePreview;
        MarkInText.Visibility = MarkOutText.Visibility = marks ? Visibility.Visible : Visibility.Collapsed;
        if (marks)
        {
            MarkInText.Text = $"I {ShowTime(_points.InPoint)}";
            MarkOutText.Text = $"O {ShowTime(_points.OutPoint(_selectedMedia!.Info))}";
        }
        MarkText.Text = _selectedMedia is { Info.IsStill: true } && !IsTimelinePreview ? $"圖片：加入時間軸為 {Timeline.StillClipDuration:0} 秒" : "";
        UpdateMarkRange();
    }

    private void UpdateMarkRange()
    {
        if (_selectedMedia == null || IsTimelinePreview || _selectedMedia.Info.Duration <= 0 || _selectedMedia.Info.IsStill)
        {
            MarkRange.Visibility = Visibility.Collapsed;
            return;
        }
        var duration = _selectedMedia.Info.Duration;
        var inPoint = _points.InPoint;
        var outPoint = _points.OutPoint(_selectedMedia.Info);
        MarkRange.Visibility = Visibility.Visible;
        Canvas.SetLeft(MarkRange, inPoint / duration * ScrubSlider.ActualWidth);
        MarkRange.Width = Math.Max(1, (outPoint - inPoint) / duration * ScrubSlider.ActualWidth);
    }

    private void OnAddToTimeline(object sender, RoutedEventArgs e)
    {
        if (_selectedMedia == null) return;
        var before = CaptureBeforeEdit();
        var result = _editor.Add(_selectedMedia.Info, _points);
        if (result.Clip == null)
        {
            ShowStatus(result.Error ?? "", StatusKind.Warning);
            return;
        }
        _history.Commit(before, "加入片段");
        TimelineView.Select(result.Clip);
        UpdateMarks();
        OnClipsChanged();
    }
}
