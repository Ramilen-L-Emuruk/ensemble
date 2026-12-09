using MultiTrackPlayer.Core.Models;

namespace MultiTrackPlayer.Tests.Video;

public sealed class VideoViewportTests
{
    [Theory]
    [InlineData(.5, .5)]
    [InlineData(.1, .8)]
    [InlineData(.9, .2)]
    public void ZoomKeepsCursorOnSameSourcePoint(double x, double y)
    {
        var fit = VideoViewport.Fit;
        var zoomed = fit.Wheel(120, x, y);
        Assert.Equal(x, zoomed.Left + x * zoomed.Extent, 10);
        Assert.Equal(y, zoomed.Top + y * zoomed.Extent, 10);
    }

    [Fact]
    public void DragFollowsPointerAndNeverExposesOutsideImage()
    {
        var zoomed = VideoViewport.Fit.Wheel(1200, .5, .5);
        var dragged = zoomed.Drag(.1, -.1);
        Assert.Equal(zoomed.Left - .1 / zoomed.Zoom, dragged.Left, 10);
        Assert.Equal(zoomed.Top + .1 / zoomed.Zoom, dragged.Top, 10);
        var corner = zoomed.Drag(-100, 100);
        Assert.Equal(1 - corner.Extent, corner.Left, 10);
        Assert.Equal(0, corner.Top);
    }

    [Fact]
    public void ZoomIsBoundedAndReturningToFitResetsOffsets()
    {
        var zoomed = VideoViewport.Fit.Wheel(int.MaxValue, .5, .5).Drag(-10, -10);
        Assert.Equal(VideoViewport.MaximumZoom, zoomed.Zoom);
        Assert.Equal(VideoViewport.Fit, zoomed.Wheel(int.MinValue, .5, .5));
        Assert.Equal(VideoViewport.Fit, VideoViewport.Fit.Drag(10, 10));
    }

    [Fact]
    public void RepeatedPanAndZoomRemainInsideImage()
    {
        var view = VideoViewport.Fit;
        var random = new Random(724);
        for (int n = 0; n < 1000; n++)
        {
            view = view.Wheel(random.Next(-240, 241), random.NextDouble(), random.NextDouble())
                .Drag(random.NextDouble() - .5, random.NextDouble() - .5);
            Assert.InRange(view.Zoom, 1, VideoViewport.MaximumZoom);
            Assert.InRange(view.Left, 0, 1 - view.Extent);
            Assert.InRange(view.Top, 0, 1 - view.Extent);
        }
    }

    [Fact]
    public void InvalidPointerCoordinatesDoNotChangeViewport()
    {
        var view = VideoViewport.Fit.Wheel(120, .5, .5);
        Assert.Equal(view, view.Wheel(120, double.NaN, .5));
        Assert.Equal(view, view.Drag(double.PositiveInfinity, 0));
    }
}
