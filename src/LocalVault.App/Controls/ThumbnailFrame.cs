using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LocalVault.App.Controls;

// Border paints rounded corners but does not clip its child to them.
public sealed class ThumbnailFrame : Border
{
    private RectangleGeometry? _clip;

    protected override Geometry GetLayoutClip(Size layoutSlotSize)
    {
        var bounds = new Rect(RenderSize);
        double radius = CornerRadius.TopLeft;
        if (_clip == null || _clip.Rect != bounds || _clip.RadiusX != radius)
        {
            _clip = new RectangleGeometry(bounds, radius, radius);
            _clip.Freeze();
        }
        return _clip;
    }
}
