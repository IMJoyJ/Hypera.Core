using Hypera.Persistence;
using Hypera.Plugins;

namespace Hypera.Runtime;

/// <summary>
/// Canvases, sprites, maps, XML documents and data tables belong to whoever's code creates them. The stores know
/// nothing of this: what a script writes, a number or a name, is turned into the store's key here, for the owner of
/// the running frame. The game's keys are what it writes. A plugin's name is stored as <c>state!name</c>, and its
/// canvas number under an id of its own. Plugins of one state have the same objects. Without linked plugins every
/// method returns its argument.
/// </summary>
public sealed partial class EmueraEngine
{
    /// <summary>The id of no canvas.</summary>
    internal const int NoCanvas = int.MaxValue;

    /// <summary>Ends the key of a game object whose name reads like a plugin's object.</summary>
    private const char GameMark = '\u0001';

    // Entry i has the canvas id NoCanvas - 1 - i: ids count down from the top, because hosts write an id into an asset
    // key with the current culture and read it back with the invariant one, which fails for a minus sign. An entry is never removed, so that a number keeps its id when the
    // canvas is disposed and created again, by a script or by an undo.
    private readonly List<(int Owner, int Number)> _pluginCanvases = [];
    private readonly Dictionary<(int Owner, int Number), int> _pluginCanvasIds = [];

    /// <summary>The first plugin of the state that a key belongs to, or <see langword="null"/> for the game.</summary>
    internal PluginUnit? OwnerOfObject(string? key)
    {
        if (Module.Linked is not { } linked || string.IsNullOrEmpty(key) || key[^1] == GameMark)
        {
            return null;
        }

        int at = key.IndexOf('!');
        if (at <= 0)
        {
            return null;
        }

        foreach (PluginUnit unit in linked.Units)
        {
            if (unit.State.Length == at && key.AsSpan(0, at).Equals(unit.State, StringComparison.OrdinalIgnoreCase))
            {
                return unit;
            }
        }

        return null;
    }

    /// <summary>
    /// The key of the running owner's own object: what creating, releasing and asking whether it exists act on.
    /// </summary>
    internal string OwnName(string name)
    {
        if (Module.Linked is null)
        {
            return name;
        }

        PluginUnit? named = OwnerOfObject(name);
        if (RunningPlugin is not { } plugin)
        {
            return named is null ? name : name + GameMark;
        }

        return named?.StateIndex == plugin.StateIndex ? name : plugin.StateName(name);
    }

    /// <summary>The key of the object that the running code reads or changes: its own, else the game's.</summary>
    internal string FindName<TStore>(string name, TStore store, Func<TStore, string, bool> exists)
    {
        if (Module.Linked is null)
        {
            return name;
        }

        string own = OwnName(name);
        if (RunningPlugin is null || exists(store, own))
        {
            return own;
        }

        return GameName(name);
    }

    /// <summary>Like <see cref="FindName"/>, but when neither has one the object is the running owner's.</summary>
    internal string FindOrOwnName<TStore>(string name, TStore store, Func<TStore, string, bool> exists)
    {
        if (Module.Linked is null)
        {
            return name;
        }

        string own = OwnName(name);
        if (RunningPlugin is null || exists(store, own))
        {
            return own;
        }

        string game = GameName(name);
        return exists(store, game) ? game : own;
    }

    // What a plugin means by a name it has no object of. Another plugin's object cannot be reached this way.
    private string GameName(string name) => OwnerOfObject(name) is null ? name : name + GameMark;

    /// <summary>A sprite name as <c>SPRITECREATE</c>, <c>SPRITECREATED</c> and <c>SPRITEDISPOSE</c> take it.</summary>
    internal string OwnSprite(string name) =>
        Module.Linked is null || string.IsNullOrWhiteSpace(name) ? name : OwnName(name.Trim());

    /// <summary>A sprite name as the functions that read or change a sprite take it.</summary>
    internal string FindSprite(string name) =>
        Module.Linked is null || string.IsNullOrWhiteSpace(name)
            ? name
            : FindName(name.Trim(), Sprites, static (sprites, key) => sprites.Exists(key));

    /// <summary>
    /// A sprite name in something that is shown. It is resolved now and stored in the shown thing, so that it means
    /// the same sprite to everybody afterwards: a plugin's full name is therefore accepted from anyone.
    /// </summary>
    internal string ShownSprite(string name)
    {
        if (Module.Linked is null || string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        string trimmed = name.Trim();
        string own = OwnName(trimmed);
        if (Sprites.Exists(own))
        {
            return own == trimmed ? name : own;
        }

        if (RunningPlugin is null || OwnerOfObject(trimmed) is not null || Sprites.Exists(trimmed))
        {
            return name;
        }

        return own;
    }

    /// <summary><see cref="ShownSprite"/> for every picture that a piece of HTML names.</summary>
    internal string ShownHtml(string html) =>
        Module.Linked is null ? html : Rendering.HtmlPrintEngine.RewriteImageSources(html, ShownSprite);

    /// <summary>Takes the running plugin's id off the pictures of a piece of HTML that it gets back.</summary>
    internal string ScriptHtml(string html)
    {
        if (RunningPlugin is not { } plugin)
        {
            return html;
        }

        string prefix = plugin.StateName(string.Empty);
        return Rendering.HtmlPrintEngine.RewriteImageSources(
            html,
            src => src.StartsWith(prefix, StringComparison.Ordinal) ? src[prefix.Length..] : src);
    }

    /// <summary>An XML document that the running code reads or changes.</summary>
    internal string FindXml(string key) =>
        FindName(key, RequireVariableStore().Xmls, static (xmls, name) => xmls.Exists(name) != 0);

    /// <summary><c>SPRITEDISPOSEALL</c>: the running owner's sprites.</summary>
    internal void DisposeOwnSprites()
    {
        if (Module.Linked is null)
        {
            Sprites.DisposeAll(onlyDynamic: true);
            return;
        }

        int? owner = RunningPlugin?.StateIndex;
        Sprites.DisposeAll(onlyDynamic: true, key => OwnerOfObject(key)?.StateIndex == owner);
    }

    /// <summary><c>REMOVEBGIMAGE</c>: a plugin removes what shows its own sprite, else what has the name.</summary>
    internal void RemoveBackground(string name)
    {
        if (Module.Linked is null || string.IsNullOrWhiteSpace(name) ||
            !ConsoleBuffer.TryRemoveBackgroundImage(OwnName(name.Trim())))
        {
            ConsoleBuffer.RemoveBackgroundImage(name);
        }
    }

    /// <summary>The canvas id of the running owner's own canvas, for the instructions that create one.</summary>
    internal int CreateCanvasId(long number)
    {
        int n = (int)number;
        if (Module.Linked is null)
        {
            return n;
        }

        // Every "no such canvas" means this id, so no script may create a surface there.
        Graphics.RefusedId = NoCanvas;
        return RunningPlugin is { } plugin ? PluginCanvasId(plugin.StateIndex, n) : GameCanvasId(n);
    }

    /// <summary>The running owner's own canvas, without giving out an id: <c>GCREATED</c> and <c>GDISPOSE</c>.</summary>
    internal int OwnCanvasId(long number)
    {
        int n = (int)number;
        if (Module.Linked is null)
        {
            return n;
        }

        if (RunningPlugin is not { } plugin)
        {
            return GameCanvasId(n);
        }

        return _pluginCanvasIds.TryGetValue((plugin.StateIndex, n), out int id) ? id : NoCanvas;
    }

    /// <summary>The canvas that the running code reads or draws on: its own, else the game's.</summary>
    internal int CanvasId(long number)
    {
        if (Module.Linked is null)
        {
            return (int)number;
        }

        int own = OwnCanvasId(number);
        return RunningPlugin is null || Graphics.IsCreated(own) ? own : GameCanvasId((int)number);
    }

    /// <summary>A canvas number in something that is shown or kept, which may be created later.</summary>
    internal int ShownCanvasId(long number)
    {
        if (Module.Linked is null)
        {
            return (int)number;
        }

        int id = CanvasId(number);
        return RunningPlugin is null || Graphics.IsCreated(id) ? id : CreateCanvasId(number);
    }

    /// <summary><c>GSAVE</c>: a plugin's numbered pictures are files of its own, and are remembered apart.</summary>
    internal bool SaveImage(int canvasId, long number)
    {
        (int key, string file) = NumberedImage((int)number);
        return Graphics.Save(canvasId, (int)number, key, file);
    }

    /// <summary><c>GLOAD</c>.</summary>
    internal bool LoadImage(int canvasId, long number)
    {
        (int key, string file) = NumberedImage((int)number);
        return Graphics.Load(canvasId, key, file);
    }

    // What names a numbered picture in memory is made like a canvas id, so that a save state treats both the same.
    private (int Key, string File) NumberedImage(int number)
    {
        if (Module.Linked is not null && RunningPlugin is { } plugin)
        {
            return (PluginCanvasId(plugin.StateIndex, number), $"{plugin.State}-img{number:D4}.png");
        }

        return (Module.Linked is null ? number : GameCanvasId(number), $"img{number:D4}.png");
    }

    // The game cannot reach a plugin's canvas by guessing its id.
    private int GameCanvasId(int number) =>
        (long)NoCanvas - 1 - number is >= 0 and long index && index < _pluginCanvases.Count ? NoCanvas : number;

    private int PluginCanvasId(int owner, int number)
    {
        if (!_pluginCanvasIds.TryGetValue((owner, number), out int id))
        {
            id = NoCanvas - 1 - _pluginCanvases.Count;
            _pluginCanvases.Add((owner, number));
            _pluginCanvasIds.Add((owner, number), id);
        }

        return id;
    }

    // -------------------------------------------------------------------------
    // Save states
    // -------------------------------------------------------------------------

    /// <summary>Who has what in a captured state. Empty while no plugin has created anything.</summary>
    private ObjectOwnerSaveState[] CaptureObjectOwners(
        VariableStoreSaveStateSnapshot variables,
        SpriteSaveStateSnapshot sprites)
    {
        if (Module.Linked is null)
        {
            return [];
        }

        var owners = new List<ObjectOwnerSaveState>();
        for (int i = 0; i < _pluginCanvases.Count; i++)
        {
            (int owner, int number) = _pluginCanvases[i];
            PluginUnit unit = Module.Linked.Units[owner];
            owners.Add(new ObjectOwnerSaveState(
                SavedObjectKind.Canvas, unit.State == unit.Id ? string.Empty : unit.State, NoCanvas - 1 - i, owner, number));
        }

        void Add(SavedObjectKind kind, string key)
        {
            if (OwnerOfObject(key) is { } unit)
            {
                owners.Add(new ObjectOwnerSaveState(kind, key, 0, unit.Index, 0));
            }
        }

        foreach (DynamicSpriteSaveStateEntry sprite in sprites.DynamicSprites)
        {
            Add(SavedObjectKind.Sprite, sprite.Name);
        }

        foreach (MapSaveStateEntry map in variables.Maps)
        {
            Add(SavedObjectKind.Map, map.Name);
        }

        foreach (XmlSaveStateEntry xml in variables.Xmls)
        {
            Add(SavedObjectKind.Xml, xml.Key);
        }

        foreach (DataTableSaveStateEntry table in variables.DataTables)
        {
            Add(SavedObjectKind.DataTable, table.Name);
        }

        return [.. owners];
    }

    /// <summary>
    /// The state as this session holds it: without the objects of plugins that are not in use, and with the canvas
    /// ids of this session. The result shares the canvases of <paramref name="payload"/>, which keeps owning them.
    /// </summary>
    private EngineSaveStatePayload ResolveObjectOwners(EngineSaveStatePayload payload, IReadOnlyList<PluginStamp> saved)
    {
        if (payload.ObjectOwners.Length == 0)
        {
            return payload;
        }

        var absent = new HashSet<(SavedObjectKind, string)>();
        var canvasIds = new Dictionary<int, int>();
        foreach (ObjectOwnerSaveState entry in payload.ObjectOwners)
        {
            string? state = entry.Kind != SavedObjectKind.Canvas ? entry.Name.Split('!')[0]
                : entry.Name.Length > 0 ? entry.Name
                : (uint)entry.Owner < (uint)saved.Count ? saved[entry.Owner].Id
                : null;
            PluginUnit? unit = Module.Linked?.Units.FirstOrDefault(u => string.Equals(u.State, state, StringComparison.OrdinalIgnoreCase));
            if (entry.Kind == SavedObjectKind.Canvas)
            {
                canvasIds[entry.CanvasId] = unit is null ? NoCanvas : PluginCanvasId(unit.StateIndex, entry.CanvasNumber);
            }
            else if (unit is null)
            {
                absent.Add((entry.Kind, entry.Name));
            }
        }

        int Id(int id) => canvasIds.TryGetValue(id, out int now) ? now : id;
        int? MaybeId(int? id) => id is { } value ? Id(value) : null;

        VariableStoreSaveStateSnapshot variables = payload.Variables with
        {
            Maps = [.. payload.Variables.Maps.Where(m => !absent.Contains((SavedObjectKind.Map, m.Name)))],
            Xmls = [.. payload.Variables.Xmls.Where(x => !absent.Contains((SavedObjectKind.Xml, x.Key)))],
            DataTables = [.. payload.Variables.DataTables.Where(t => !absent.Contains((SavedObjectKind.DataTable, t.Name)))],
        };
        var sprites = new SpriteSaveStateSnapshot(
        [
            .. payload.Sprites.DynamicSprites
                .Where(s => !absent.Contains((SavedObjectKind.Sprite, s.Name)))
                .Select(s => s with { Frames = [.. s.Frames.Select(f => f with { GraphicsId = MaybeId(f.GraphicsId) })] }),
        ]);
        var graphics = new GraphicsSaveStateSnapshot
        {
            Surfaces = [.. payload.Graphics.Surfaces.Where(s => Id(s.Id) != NoCanvas).Select(s => s.WithId(Id(s.Id)))],
            MemorySavedImages =
            [
                .. payload.Graphics.MemorySavedImages
                    .Where(i => Id(i.Key) != NoCanvas)
                    .Select(i => KeyValuePair.Create(Id(i.Key), i.Value)),
            ],
        };
        var console = payload.Console with
        {
            CbgLayers = [.. payload.Console.CbgLayers.Select(l => l with { GraphicsId = MaybeId(l.GraphicsId) })],
            CbgButtonMapGraphicsId = MaybeId(payload.Console.CbgButtonMapGraphicsId),
        };

        return new EngineSaveStatePayload
        {
            Variables = variables,
            Characters = payload.Characters,
            CallStack = payload.CallStack,
            EventStack = payload.EventStack,
            SystemFlow = payload.SystemFlow,
            Console = console,
            Graphics = graphics,
            Sprites = sprites,
            Engine = payload.Engine,
        };
    }
}
