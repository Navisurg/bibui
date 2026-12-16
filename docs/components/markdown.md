# Markdown

A read-only Markdown viewer built from boxes and texts. It supports CommonMark
blocks and inlines, with GFM tables, task items, strikethrough and bare-URL
autolinks. A paragraph wraps as one paragraph across its styles: a bold word, a
code span and plain text break together. Links and task boxes take the press and
report it. Given an edit state, its text can be selected and copied. The
viewer never changes the source.

![markdown-basic](images/markdown-basic.png)

| A table | The same table, narrow |
|---|---|
| ![markdown-table](images/markdown-table.png) | ![markdown-narrow](images/markdown-narrow.png) |

Fixtures: `markdown-basic`, `markdown-table` and `markdown-narrow`.

## Build

```cs
public static MarkdownWidget Markdown(
    this BibuiRuntime runtime,
    string id,
    BibuiStr source,
    float? width = null,
    ComponentSize textSize = ComponentSize.Md,
    bool keepLineBreaks = false)

public static MarkdownWidget Markdown(
    this BibuiRuntime runtime,
    string id,
    BibuiStr source,
    TextEditState edit,
    uint events = TextField.MultiLineReadOnlyEvents,
    float? width = null,
    ComponentSize textSize = ComponentSize.Md,
    bool keepLineBreaks = false)

public static MarkdownWidget Markdown(
    this BibuiRuntime runtime,
    string id,
    MarkdownDocument document,
    float? width = null,
    ComponentSize textSize = ComponentSize.Md)

public static MarkdownWidget Markdown(
    this BibuiRuntime runtime,
    string id,
    MarkdownDocument document,
    TextEditState edit,
    uint events = TextField.MultiLineReadOnlyEvents,
    float? width = null,
    ComponentSize textSize = ComponentSize.Md)

public static void ToggleTask(BibuiStr source, int offset);

public readonly record struct MarkdownWidget(Box Node, string? ClickedLink, int ToggledTask)
{
    public bool LinkClicked { get; }
    public bool TaskClicked { get; }
}
```

| Parameter | Meaning |
|---|---|
| `id` | The viewer's retained root. Its links, task boxes and wide tables are retained boxes under it. |
| `source` | The Markdown, in a buffer you own. It is parsed once and cached per runtime and id until the text changes, so a frame costs one comparison and the build. |
| `document` | A document you parsed with `MarkdownDocument.Parse` and keep yourself. This skips the comparison. |
| `width` | The viewer's width. With null, it is as wide as its parent, which must then have a width of its own. It is as tall as the document. |
| `textSize` | Body text size. Headings use the steps above it. |
| `keepLineBreaks` | Every line break in a paragraph breaks the line, as in mail and chat. Without it, as CommonMark has it, a line break is a space unless two spaces or a backslash end the line. `MarkdownDocument.Parse(text, keepLineBreaks)` parses the same way. |
| `edit` | Makes the text selectable, the selection kept here (see *Selection*). Without it, the viewer takes no press but its links' and task boxes'. |
| `events` | What the selectable viewer takes while focused, as a read-only field's: `Navigate` for Ctrl+A, `Copy` for Ctrl+C. With 0 it only shows the text. |

Emphasis is set in the italic, strong emphasis in the semibold, and the two
together in the semibold italic (`FontWeight.Italic`, `Bold` and
`BoldItalic`): Inter's, or the theme's body family's when it registers them
(`FontRegistry`). Code inside emphasis is set in the mono family's italic,
which, with no mono family, is Inter Italic.

## Source spans

Every `MarkdownBlock` says which lines of the source it came from, in
`SourceStart` and `SourceEnd`: char offsets into the text you parsed, the end
exclusive.

- A block's span is whole lines, from the first char of its first line to the
  last char of its last, before the line break. It includes the indent and the
  markers: the `#`s of a heading, a fence, a setext underline, a `>`, a list
  marker, a table's delimiter row.
- A nested block shares its lines with its containers' markers: the paragraph
  in `> text` spans the whole line.
- Blank lines after a block are not its own, and nor are lines that are only
  link reference definitions. A paragraph that opens with a definition spans it.
- The text between two top-level blocks is blank lines and definitions.
- An unclosed fence ends at its last line that is not blank, though the code
  block it draws keeps the blank lines after it.
- A quote or list item keeps the lines its markers are on, even when they
  hold only link reference definitions.
- The document spans the whole source, from 0.

## Selection

Given a `TextEditState`, the viewer's text can be selected as a read-only
multi-line field's can:

- A press puts the cursor under the pointer, and a drag selects up to it,
  across lines and blocks. Shift with a press extends a selection that has focus.
- A double press selects a word, and a triple press the paragraph or code
  block; dragged on, they select by words or paragraphs.
- With focus, Ctrl+A selects everything and Ctrl+C copies the selection, as
  `events` allows, and Escape gives focus up. Nothing else is taken: the keys
  stay the app's.
- The selection is drawn behind the selected glyphs, dimmer without focus.
- The pointer is an I-beam over its text (`CursorShape.Text`), as over a text
  field, and stays the default over links and task boxes.

`Cursor` and `Mark` are offsets in the document's plain text: its text in
reading order, as Ctrl+C copies it. The lines of a paragraph are joined by the
space their wrap took, a hard line break and the lines of a code block by a
line break, blocks by a blank line (items of a tight list by a line break),
table rows by a line break and cells by a tab. List markers and task boxes are
not part of it. When the source changes, the offsets stay where they are,
clamped to the new text.

## Claims and reports

- Each link and each task box claims `InteractionKinds.LeftPress`. A table wider
  than the viewer scrolls sideways (`ViewScrollX | ClampX | Clip`).
- Selectable, the viewer claims `LeftPress | Keyboard`, and asks after
  its links and task boxes, so their presses stay theirs. A press it takes is
  drawn the next frame.
- It returns a `MarkdownWidget`. `ClickedLink` is the destination of a link
  clicked this frame. `ToggledTask` is the source offset of a task box clicked
  this frame, or -1.

## State the caller owns

The source, and the `TextEditState` that holds the selection when you give
one. To tick a task, pass `ToggledTask` to
`Markdown.ToggleTask(source, offset)`, which edits your `BibuiStr` in place. To
open a link, act on `ClickedLink` yourself.

## Theme tokens

- Links: `Accent`. Code spans, code blocks and table headers: `SurfaceRaised`.
- Task boxes: an `Accent` fill and edge when ticked, with an `AccentForeground`
  check and an `AccentHover` hover edge. Otherwise a `Surface` fill, a
  `BorderHover` edge and a `BorderFocus` hover edge.
- Rules, quote bars and table lines: `Border`, `runtime.Theme.Borders.Width`
  wide, and `Borders.Strong` where heavier.
- Body text `TextPrimary`, quieter text (quotes) `TextSecondary`. Spacing is
  scaled by `runtime.Theme.Density`.

## Example

```csharp
using Bibui.Core;
using Bibui.Core.Runtime;

sealed class ReleaseNotes
{
    // The caller's state: the source, which a ticked task rewrites.
    readonly BibuiStr _source = BibuiStr.FromStrLit("""
        ## Before release

        - [x] Tag the build
        - [ ] Publish the [notes](https://example.com/notes)
        """);

    public string? OpenedLink { get; private set; }

    public UiNode Build(BibuiRuntime runtime)
    {
        var notes = runtime.Markdown("release-notes", _source, width: 480f);
        if (notes.TaskClicked) Markdown.ToggleTask(_source, notes.ToggledTask);
        if (notes.LinkClicked) OpenedLink = notes.ClickedLink;
        return notes;
    }
}
```
