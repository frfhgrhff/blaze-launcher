using System;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Quartzcraft.Services.Editor;

namespace Quartzcraft.Views.Pages;

/// <summary>光标挨着的括号与它的配对括号同时加底色，括号不配对时只高亮当前这个。</summary>
internal sealed class EditorBracketRenderer : IBackgroundRenderer
{
    private const int MaxScan = 200_000;
    private readonly TextEditor _editor;
    private readonly IBrush _fill;
    private readonly IPen _pen;

    public EditorBracketRenderer(TextEditor editor)
    {
        _editor = editor;
        var color = EditorTheme.BracketColor;
        _fill = new SolidColorBrush(color, 0.20);
        _pen = new Pen(new SolidColorBrush(color, 0.75), 1);
        editor.TextArea.Caret.PositionChanged += (_, _) => Invalidate();
        editor.TextChanged += (_, _) => Invalidate();
    }

    public KnownLayer Layer => KnownLayer.Selection;

    private void Invalidate()
    {
        try { _editor.TextArea.TextView.InvalidateLayer(Layer); } catch { }
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        var doc = textView.Document;
        if (doc is null || doc.TextLength == 0) return;

        var (first, second) = FindMatch(doc, _editor.CaretOffset);
        if (first < 0) return;

        DrawAt(textView, drawingContext, first);
        if (second >= 0) DrawAt(textView, drawingContext, second);
    }

    private void DrawAt(TextView textView, DrawingContext dc, int offset)
    {
        try
        {
            var segment = new TextSegment { StartOffset = offset, Length = 1 };
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment, false))
                dc.DrawRectangle(_fill, _pen, rect);
        }
        catch { }
    }

    private static (int First, int Second) FindMatch(TextDocument doc, int caret)
    {
        int pos = -1;
        if (caret > 0 && IsBracket(doc.GetCharAt(caret - 1))) pos = caret - 1;
        else if (caret < doc.TextLength && IsBracket(doc.GetCharAt(caret))) pos = caret;
        if (pos < 0) return (-1, -1);

        char ch = doc.GetCharAt(pos);
        var (open, close) = ch switch
        {
            '(' => ('(', ')'),
            '[' => ('[', ']'),
            '{' => ('{', '}'),
            ')' => ('(', ')'),
            ']' => ('[', ']'),
            '}' => ('{', '}'),
            _ => ('\0', '\0'),
        };
        if (open == '\0') return (-1, -1);

        bool forward = ch == open;
        char target = forward ? close : open;
        int depth = 1;
        int len = doc.TextLength;
        int scanned = 0;
        for (int i = pos + (forward ? 1 : -1); i >= 0 && i < len && scanned < MaxScan; i += forward ? 1 : -1, scanned++)
        {
            char c = doc.GetCharAt(i);
            if (c == ch) depth++;
            else if (c == target)
            {
                depth--;
                if (depth == 0) return (pos, i);
            }
        }
        return (pos, -1);
    }

    private static bool IsBracket(char c) => c is '(' or ')' or '[' or ']' or '{' or '}';
}
