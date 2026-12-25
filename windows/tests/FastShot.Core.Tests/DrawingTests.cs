using System.Windows;
using FastShot;
using Xunit;

namespace FastShot.Core.Tests;

public class DrawingTests
{
    static AnnotationController Controller(EditorTool tool) => new(new ToolState(tool));

    static void Stroke(AnnotationController controller, params Point[] points)
    {
        controller.MouseDown(points[0], 1, 8);
        foreach (var point in points.Skip(1)) controller.MouseDragged(point, false);
        controller.MouseUp();
    }

    [Theory]
    [InlineData(EditorTool.Pen)]
    [InlineData(EditorTool.Marker)]
    public void StrokesThatStartOnThePreviousOneAreDrawnInsteadOfMovingIt(EditorTool tool)
    {
        var controller = Controller(tool);
        Stroke(controller, new(100, 100), new(150, 150), new(200, 100));
        Assert.True(controller.Selected is null);
        var first = controller.Annotations[0].Points.ToArray();
        Stroke(controller, new(100, 100), new(100, 200)); // on a corner of the first stroke's box
        Stroke(controller, new(150, 150), new(150, 250)); // on the first stroke itself
        Assert.Equal(3, controller.Annotations.Count);
        Assert.Equal(first, controller.Annotations[0].Points);
    }

    [Fact]
    public void ShapesStaySelectedSoTheyCanBeAdjusted()
    {
        var controller = Controller(EditorTool.Rectangle);
        Stroke(controller, new(10, 10), new(60, 60));
        Assert.Equal(AnnotationKind.rectangle, controller.Selected?.Kind);
    }

    [Fact]
    public void PickingUpThePenDropsTheSelection()
    {
        var controller = Controller(EditorTool.Rectangle);
        Stroke(controller, new(10, 10), new(60, 60));
        controller.Tools.Tool = EditorTool.Pen;
        Assert.True(controller.Selected is null);
        Assert.False(controller.Tools.HasSelection);
    }

    [Fact]
    public void DrawingToolsShowAPenAlsoOverMarks()
    {
        var controller = Controller(EditorTool.Pen);
        Stroke(controller, new(100, 100), new(200, 100));
        Assert.Same(System.Windows.Input.Cursors.Pen, controller.CursorAt(new(100, 100), 8));
        controller.Tools.Tool = EditorTool.Rectangle;
        Assert.Same(System.Windows.Input.Cursors.Pen, controller.CursorAt(new(400, 400), 8));
        controller.Tools.Tool = EditorTool.Select;
        Assert.Null(controller.CursorAt(new(400, 400), 8));
    }
}
