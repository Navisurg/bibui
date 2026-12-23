using System.Numerics;
using Bibui.Core;
using Bibui.Core.TextEdit;
using Bibui.Models;
using Bibui.Socket;

// The theme picker's data: what the tree is read into each frame, and the state that lives across frames. Functions
// over it are in Read.cs (tree → these), Ui.cs (these → the UI), Write.cs (these → tree) and App.cs (the commands).

/// <summary>
/// The app's one state block, made at setup and handed to every function. On the UI thread only. The tree is the
/// truth: Theme, Panels and the context are remade from it at the top of every frame; Views and the sample fields are
/// the only state that outlives a frame without being in the tree.
/// </summary>
sealed class AppState
{
    public Model<Context> Model = null!;       // setup's: the tree and the commands; never replaced
    public AppSocket? Socket;                  // setup's: null unless BIBUI_SOCKET=1
    public long Frame;                         // the loop's: counts frames, what view states are stamped with

    public Theme Theme;                        // Read's, every frame, from theme; the build edits it, Write writes the edits back
    public Theme Shown;                        // the theme last given to the runtime: SetTheme asks for a frame, so it is called only when Theme differs

    public FloatingPanel[] Panels = new FloatingPanel[16];   // Read's, every frame, from floating, in tree order: the last is on top
    public int PanelCount;                                   // how many of Panels are this frame's

    public Dictionary<NodeId, ViewState> Views = new();      // keyed on a panel's id; stamped by Read, evicted by Write when not stamped this frame

    public string[] Fonts = [];                // setup's: the families the font chooser offers, Inter (built in) first; font.load adds to it

    // The surface's sample controls: they only show the theme, so their values are not the model's.
    public BibuiStr SampleText = new(64);
    public TextEditState SampleEdit = new();
    public float SampleValue = 40f;
    public int SampleRow = 1;

    // A screenshot asked for (the screenshot command): Asked until the frame drawn next is read, Taken after, with
    // why when it was not written. Written by App.Apply and by the loop between Draw and Present.
    public Shot ShotState;
    public string ShotPath = "";
    public string ShotWhy = "";
}

/// <summary>The theme, as the build uses it: theme's children parsed, a default for each that is missing.</summary>
record struct Theme
{
    public UiColor Background, Surface, Text, TextWeak, Hot, Active;
    public string Font;
    public float FontSize, HeadingSize, Radius;
}

/// <summary>One floating panel: a panel node under floating, read each frame.</summary>
struct FloatingPanel
{
    public NodeId Id;            // the panel node: its view state's key, and what panel.focus and panel.close name
    public PanelKind Shows;
    public NodeId Edits;         // the theme node a colour picker or font chooser edits; none for the theme panel
    public Vector2 At;           // x and y; the build moves it while the title is dragged, Write writes it back
    public bool Selected;        // it carries selected: the context, drawn with the active border
}

enum PanelKind { None, Theme, Color, Font }

/// <summary>
/// What a panel keeps across frames that is not in the tree. Made the first frame its panel is read, stamped every
/// frame it is, evicted the first frame it is not.
/// </summary>
struct ViewState
{
    public long TouchedFrame;    // AppState.Frame when its panel was last read
    public float ScrollY;        // unused: every panel fits
    public Vector4 Hsva;         // a colour picker's colour as edited, each 0..1: kept so a hue survives a grey or black
    public uint StartRgba;       // the colour Hsva was made from or last wrote: the tree differing from it means it changed elsewhere
    public Vector2 DragOffset;   // the pointer's offset from the panel's corner when the title was pressed
    public bool Dragging;        // the title is held this frame: Write writes x and y back
    public (string Why, long UntilMs) Refusal;   // App.Apply's, when a font.load pushed in this panel is refused: shown under the font box until Environment.TickCount64 passes UntilMs
}

/// <summary>Where a screenshot asked for is: none, asked and not yet read, read (written, or why not).</summary>
enum Shot { None, Asked, Taken }
