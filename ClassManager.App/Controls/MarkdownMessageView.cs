using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using WpfList = System.Windows.Documents.List;
using WpfTable = System.Windows.Documents.Table;

namespace ClassManager.App.Controls;

/// <summary>原生可选择 Markdown。一个回答一个文档，增量更新合并；不加载远程图片或执行 HTML。</summary>
public sealed class MarkdownMessageView : RichTextBox
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().DisableHtml().Build();
    private readonly DispatcherTimer _renderTimer;
    private string? _renderedText;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(MarkdownMessageView), new PropertyMetadata(string.Empty, OnContentChanged));
    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
        nameof(IsStreaming), typeof(bool), typeof(MarkdownMessageView), new PropertyMetadata(false, OnContentChanged));
    public static readonly DependencyProperty IsPlainTextProperty = DependencyProperty.Register(
        nameof(IsPlainText), typeof(bool), typeof(MarkdownMessageView), new PropertyMetadata(false, OnContentChanged));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public bool IsStreaming { get => (bool)GetValue(IsStreamingProperty); set => SetValue(IsStreamingProperty, value); }
    public bool IsPlainText { get => (bool)GetValue(IsPlainTextProperty); set => SetValue(IsPlainTextProperty, value); }

    public MarkdownMessageView()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 16;
        FontWeight = FontWeights.Normal;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(ForegroundProperty, "AiTextBrush");
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); Render(); };
        Loaded += (_, _) => Render();
        Unloaded += (_, _) => _renderTimer.Stop();
    }

    private static void OnContentChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var view = (MarkdownMessageView)sender;
        if (!view.IsLoaded) return;
        if (view.IsStreaming)
        {
            if (!view._renderTimer.IsEnabled) view._renderTimer.Start();
        }
        else { view._renderTimer.Stop(); view.Render(); }
    }

    private void Render()
    {
        var text = Text ?? string.Empty;
        var cacheKey = (IsPlainText ? "plain:" : "md:") + text;
        if (_renderedText == cacheKey) return;
        // 不在用户选择文本时重建选区；流式结束后仍会完整刷新。
        if (IsStreaming && !Selection.IsEmpty) return;
        var doc = NewDocument();
        try
        {
            if (IsPlainText) doc.Blocks.Add(new Paragraph(new Run(text)) { Margin = new Thickness(0) });
            else foreach (var block in Markdown.Parse(text, Pipeline)) AddBlock(doc.Blocks, block);
        }
        catch
        {
            // 不完整流式语法或异常输入不应让整个聊天页崩溃。
            doc.Blocks.Clear();
            doc.Blocks.Add(new Paragraph(new Run(text)));
        }
        Document = doc;
        _renderedText = cacheKey;
    }

    private FlowDocument NewDocument() => new()
    {
        PagePadding = new Thickness(0), FontFamily = FontFamily, FontSize = FontSize,
        LineHeight = 27, TextAlignment = TextAlignment.Left,
    };

    private static void AddBlock(BlockCollection destination, Markdig.Syntax.Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = Paragraph(heading);
                title.FontSize = heading.Level switch { 1 => 25, 2 => 21, _ => 18 };
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, 14, 0, 8);
                destination.Add(title);
                break;
            case ParagraphBlock paragraph:
                destination.Add(Paragraph(paragraph));
                break;
            case FencedCodeBlock code:
                destination.Add(CodeBlock(code.Lines.ToString(), code.Info ?? "代码"));
                break;
            case CodeBlock code:
                destination.Add(CodeBlock(code.Lines.ToString(), "代码"));
                break;
            case ListBlock list:
                var output = new WpfList { MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc, Margin = new Thickness(0, 4, 0, 12), Padding = new Thickness(24, 0, 0, 0) };
                if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start)) output.StartIndex = Math.Max(1, start);
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var target = new System.Windows.Documents.ListItem { Margin = new Thickness(0, 0, 0, 4) };
                    foreach (var child in item) AddBlock(target.Blocks, child);
                    output.ListItems.Add(target);
                }
                destination.Add(output);
                break;
            case QuoteBlock quote:
                var section = new Section { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(14, 2, 0, 2), Margin = new Thickness(0, 8, 0, 12) };
                section.SetResourceReference(Section.BorderBrushProperty, "AiAccentBrush");
                section.SetResourceReference(TextElement.ForegroundProperty, "AiSecondaryBrush");
                foreach (var child in quote) AddBlock(section.Blocks, child);
                destination.Add(section);
                break;
            case MdTable table:
                destination.Add(TableBlock(table));
                break;
            case ThematicBreakBlock:
                var divider = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 12) };
                divider.SetResourceReference(Border.BackgroundProperty, "AiStrokeBrush");
                destination.Add(new BlockUIContainer(divider));
                break;
            case ContainerBlock container:
                foreach (var child in container) AddBlock(destination, child);
                break;
            case LeafBlock leaf:
                destination.Add(Paragraph(leaf));
                break;
        }
    }

    private static Paragraph Paragraph(LeafBlock source)
    {
        var result = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
        if (source.Inline is not null) AddInlines(result.Inlines, source.Inline);
        else result.Inlines.Add(new Run(source.Lines.ToString()));
        return result;
    }

    private static void AddInlines(InlineCollection target, ContainerInline container)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal: target.Add(new Run(literal.Content.ToString())); break;
                case CodeInline code:
                    var run = new Run(code.Content) { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 14 };
                    run.SetResourceReference(TextElement.BackgroundProperty, "AiUserBrush");
                    target.Add(run);
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterChar == '~' ? new Span { TextDecorations = TextDecorations.Strikethrough }
                        : emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    AddInlines(span.Inlines, emphasis);
                    target.Add(span);
                    break;
                case LinkInline link when !link.IsImage:
                    var hyperlink = Link(link.Url);
                    AddInlines(hyperlink.Inlines, link);
                    target.Add(hyperlink);
                    break;
                case LinkInline image:
                    target.Add(new Run("[图片：")); AddInlines(target, image); target.Add(new Run("]"));
                    break;
                case AutolinkInline auto:
                    var autoLink = Link(auto.Url); autoLink.Inlines.Add(new Run(auto.Url)); target.Add(autoLink);
                    break;
                case LineBreakInline: target.Add(new LineBreak()); break;
                case ContainerInline child: AddInlines(target, child); break;
                default: target.Add(new Run(inline.ToString())); break;
            }
        }
    }

    private static Hyperlink Link(string? address)
    {
        var link = new Hyperlink();
        link.SetResourceReference(TextElement.ForegroundProperty, "AiAccentBrush");
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            link.NavigateUri = uri;
            link.ToolTip = address;
            link.RequestNavigate += (_, e) => { try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { } e.Handled = true; };
        }
        return link;
    }

    private static BlockUIContainer CodeBlock(string text, string language)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var bar = new DockPanel { Margin = new Thickness(10, 4, 6, 2) };
        var copy = new Button { Content = "复制代码", ToolTip = "复制整个代码块", Padding = new Thickness(8, 4, 8, 4), FontSize = 11 };
        copy.SetResourceReference(StyleProperty, "AiQuietButton");
        copy.Click += (_, _) => { try { Clipboard.SetText(text); copy.Content = "已复制"; } catch { copy.Content = "请重试"; } };
        DockPanel.SetDock(copy, Dock.Right); bar.Children.Add(copy);
        var label = new TextBlock { Text = language, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "AiSecondaryBrush"); bar.Children.Add(label);
        grid.Children.Add(bar);
        var code = new TextBox
        {
            Text = text.TrimEnd(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, Padding = new Thickness(12, 6, 12, 12),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 400,
        };
        code.SetResourceReference(TextBox.ForegroundProperty, "AiTextBrush");
        Grid.SetRow(code, 1); grid.Children.Add(code);
        var border = new Border { Child = grid, CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 6, 0, 14) };
        border.SetResourceReference(Border.BackgroundProperty, "AiSidebarBrush");
        return new BlockUIContainer(border);
    }

    private static BlockUIContainer TableBlock(MdTable source)
    {
        var table = new WpfTable { CellSpacing = 0 };
        var rows = new TableRowGroup(); table.RowGroups.Add(rows);
        var columnCount = Math.Max(1, source.OfType<MdTableRow>().Select(r => r.Count).DefaultIfEmpty(1).Max());
        for (var i = 0; i < columnCount; i++) table.Columns.Add(new TableColumn { Width = new GridLength(140) });
        foreach (var row in source.OfType<MdTableRow>())
        {
            var output = new TableRow(); rows.Rows.Add(output);
            foreach (var cell in row.OfType<MdTableCell>())
            {
                var target = new TableCell { Padding = new Thickness(10, 7, 10, 7), BorderThickness = new Thickness(0, 0, 0, 1) };
                target.SetResourceReference(TableCell.BorderBrushProperty, "AiStrokeBrush");
                foreach (var child in cell) AddBlock(target.Blocks, child);
                if (row.IsHeader) { target.FontWeight = FontWeights.SemiBold; target.SetResourceReference(TextElement.BackgroundProperty, "AiSidebarBrush"); }
                output.Cells.Add(target);
            }
        }
        var doc = new FlowDocument(table) { PagePadding = new Thickness(0), FontSize = 14, FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI") };
        var view = new RichTextBox { Document = doc, IsReadOnly = true, BorderThickness = new Thickness(0), Padding = new Thickness(0), Background = Brushes.Transparent, Width = columnCount * 140 + 4 };
        view.SetResourceReference(ForegroundProperty, "AiTextBrush");
        return new BlockUIContainer(new ScrollViewer { Content = view, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 6, 0, 14) });
    }
}
