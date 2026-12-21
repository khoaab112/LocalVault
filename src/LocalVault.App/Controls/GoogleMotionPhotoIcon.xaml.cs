using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LocalVault.App.Controls;

public enum MotionPhotoIconState
{
    Idle = 0,
    Loading = 1,
    Playing = 2
}

/// <summary>
/// Icon Live/Motion Photo bê nguyên hình học SVG từ Google Photos kèm hiệu ứng chuyển trạng thái:
/// - Idle: Tam giác Play + vòng khuyết đứng yên
/// - Loading: Ẩn tam giác, vòng khuyết + chấm tròn xoay nhanh báo đang tải luồng video
/// - Playing: Hiện 2 thanh Pause (||) + vòng khuyết và chấm tròn quay mượt quanh tâm
/// </summary>
public partial class GoogleMotionPhotoIcon : UserControl
{
    private MotionPhotoIconState _state = MotionPhotoIconState.Idle;

    public GoogleMotionPhotoIcon()
    {
        InitializeComponent();
        Foreground = Brushes.White;
    }

    public MotionPhotoIconState State
    {
        get => _state;
        set
        {
            if (_state == value)
                return;
            _state = value;
            ApplyStateVisuals(value);
        }
    }

    public void ResetImmediate()
    {
        _state = MotionPhotoIconState.Idle;
        OrbitRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        OrbitRotate.Angle = 0;

        PlayTrianglePath.BeginAnimation(OpacityProperty, null);
        PlayTrianglePath.Opacity = 1.0;
        PlayTriangleScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PlayTriangleScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PlayTriangleScale.ScaleX = 1.0;
        PlayTriangleScale.ScaleY = 1.0;

        PauseBarsPath.BeginAnimation(OpacityProperty, null);
        PauseBarsPath.Opacity = 0.0;
        PauseBarsScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PauseBarsScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PauseBarsScale.ScaleX = 0.4;
        PauseBarsScale.ScaleY = 0.4;

        BrokenRingPath.StrokeDashArray = new DoubleCollection { 24.488, 3.986 };
        OrbitDotPath.Opacity = 1.0;
    }

    private void ApplyStateVisuals(MotionPhotoIconState state)
    {
        var morphDuration = TimeSpan.FromMilliseconds(170);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        switch (state)
        {
            case MotionPhotoIconState.Idle:
                // Hiện lại tam giác Play, ẩn 2 thanh Pause
                AnimateCenterElement(PlayTrianglePath, PlayTriangleScale, visible: true, morphDuration, ease);
                AnimateCenterElement(PauseBarsPath, PauseBarsScale, visible: false, morphDuration, ease);
                BrokenRingPath.StrokeDashArray = new DoubleCollection { 24.488, 3.986 };
                OrbitDotPath.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, morphDuration));

                // Dừng xoay mượt về góc gần nhất chia hết cho 360° (hoặc 0°)
                double currentAngle = OrbitRotate.Angle % 360.0;
                double targetAngle = currentAngle > 180.0 ? 360.0 : 0.0;
                var settle = new DoubleAnimation
                {
                    From = currentAngle,
                    To = targetAngle,
                    Duration = TimeSpan.FromMilliseconds(260),
                    EasingFunction = ease
                };
                settle.Completed += (_, _) =>
                {
                    if (_state == MotionPhotoIconState.Idle)
                    {
                        OrbitRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                        OrbitRotate.Angle = 0;
                    }
                };
                OrbitRotate.BeginAnimation(RotateTransform.AngleProperty, settle);
                break;

            case MotionPhotoIconState.Loading:
                // Đang nạp video Live Photo: ẩn cả Play & Pause, vòng hở lớn hơn chút và quay nhanh
                AnimateCenterElement(PlayTrianglePath, PlayTriangleScale, visible: false, morphDuration, ease);
                AnimateCenterElement(PauseBarsPath, PauseBarsScale, visible: false, morphDuration, ease);
                BrokenRingPath.StrokeDashArray = new DoubleCollection { 19.5, 8.97 };
                OrbitDotPath.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, morphDuration));

                StartSpinAnimation(secondsPerRevolution: 0.78);
                break;

            case MotionPhotoIconState.Playing:
                // Đang phát Live Photo: hiện 2 thanh Pause (||) + vòng nguyên bản xoay đều mượt mà
                AnimateCenterElement(PlayTrianglePath, PlayTriangleScale, visible: false, morphDuration, ease);
                AnimateCenterElement(PauseBarsPath, PauseBarsScale, visible: true, morphDuration, ease);
                BrokenRingPath.StrokeDashArray = new DoubleCollection { 24.488, 3.986 };
                OrbitDotPath.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, morphDuration));

                StartSpinAnimation(secondsPerRevolution: 2.0);
                break;
        }
    }

    private void StartSpinAnimation(double secondsPerRevolution)
    {
        double startAngle = OrbitRotate.Angle % 360.0;
        var spin = new DoubleAnimation
        {
            From = startAngle,
            To = startAngle + 360.0,
            Duration = TimeSpan.FromSeconds(secondsPerRevolution),
            RepeatBehavior = RepeatBehavior.Forever
        };
        OrbitRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private static void AnimateCenterElement(
        UIElement target,
        ScaleTransform scale,
        bool visible,
        TimeSpan duration,
        IEasingFunction ease)
    {
        target.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            To = visible ? 1.0 : 0.0,
            Duration = duration,
            EasingFunction = ease
        });

        var scaleAnim = new DoubleAnimation
        {
            To = visible ? 1.0 : 0.45,
            Duration = duration,
            EasingFunction = ease
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
    }
}
