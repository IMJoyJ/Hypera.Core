using Hypera.Localization;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Rendering;
using Hypera.Runtime.Determinism;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static long ExecuteBuiltinMethodIntExtended(
        EmueraEngine engine,
        CallFrame frame,
        BuiltinMethodKind kind,
        CallWindow w,
        VariableStore vars)
    {
        switch (kind)
        {
            // Graphics / Sprite / CBG Built-in Methods
            case BuiltinMethodKind.GCREATE:
                return engine.Graphics.Create(engine.CreateCanvasId(w.GetInt(0)), (int)w.GetInt(1), (int)w.GetInt(2)) ? 1L : 0L;
            case BuiltinMethodKind.GCREATEFROMFILE:
            {
                int gid = engine.CreateCanvasId(w.GetInt(0));
                string imgPath = w.GetStr(1);
                int imgIdx = w.HasArg(2) ? (int)w.GetInt(2) : 0;
                bool ok = engine.Graphics.CreateFromFile(gid, engine.FileSystem, imgPath, imgIdx);
                if (!ok)
                {
                    engine.RecordDiagnostic(
                        "GFX",
                        EngineText.Of("diag.runtime.gcreatefromfile_failed", w.GetInt(0), imgPath),
                        dedupeKey: $"GCREATEFROMFILE:{imgPath}");
                }

                return ok ? 1L : 0L;
            }
            case BuiltinMethodKind.GDISPOSE:
                return engine.Graphics.DisposeSurface(engine.OwnCanvasId(w.GetInt(0))) ? 1L : 0L;
            case BuiltinMethodKind.GCREATED:
                return engine.Graphics.IsCreated(engine.OwnCanvasId(w.GetInt(0))) ? 1L : 0L;
            case BuiltinMethodKind.GWIDTH:
                return engine.Graphics.TryGetSurface(engine.CanvasId(w.GetInt(0)), out GraphicsSurface gw) ? gw.Width : 0L;
            case BuiltinMethodKind.GHEIGHT:
                return engine.Graphics.TryGetSurface(engine.CanvasId(w.GetInt(0)), out GraphicsSurface gh) ? gh.Height : 0L;
            case BuiltinMethodKind.GCLEAR:
                return w.Count >= 6
                    ? (engine.Graphics.ClearRect(engine.CanvasId(w.GetInt(0)), (uint)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3), (int)w.GetInt(4), (int)w.GetInt(5)) ? 1L : 0L)
                    : (engine.Graphics.Clear(engine.CanvasId(w.GetInt(0)), (uint)w.GetInt(1)) ? 1L : 0L);
            case BuiltinMethodKind.GFILLRECTANGLE:
                return engine.Graphics.FillRectangle(engine.CanvasId(w.GetInt(0)), (int)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3), (int)w.GetInt(4)) ? 1L : 0L;
            case BuiltinMethodKind.GSETBRUSH:
                return engine.Graphics.SetBrush(engine.CanvasId(w.GetInt(0)), (uint)w.GetInt(1)) ? 1L : 0L;
            case BuiltinMethodKind.GGETBRUSH:
                return engine.Graphics.GetBrush(engine.CanvasId(w.GetInt(0)));
            case BuiltinMethodKind.GSETPEN:
                return engine.Graphics.SetPen(engine.CanvasId(w.GetInt(0)), (uint)w.GetInt(1), w.HasArg(2) ? (float)w.GetInt(2, 1) : 1f) ? 1L : 0L;
            case BuiltinMethodKind.GGETPEN:
                return engine.Graphics.GetPen(engine.CanvasId(w.GetInt(0)));
            case BuiltinMethodKind.GGETPENWIDTH:
                return engine.Graphics.GetPenWidth(engine.CanvasId(w.GetInt(0)));
            case BuiltinMethodKind.GSETFONT:
                return engine.Graphics.SetFont(engine.CanvasId(w.GetInt(0)), w.GetStr(1), (float)w.GetInt(2), w.HasArg(3) ? (FontStyleFlags)(w.GetInt(3) & 0xF) : FontStyleFlags.Regular) ? 1L : 0L;
            case BuiltinMethodKind.GGETFONTSIZE:
                return engine.Graphics.GetFontSize(engine.CanvasId(w.GetInt(0)));
            case BuiltinMethodKind.GGETFONTSTYLE:
                return (long)engine.Graphics.GetFontStyle(engine.CanvasId(w.GetInt(0)));
            case BuiltinMethodKind.GDASHSTYLE:
                return engine.Graphics.SetDashStyle(engine.CanvasId(w.GetInt(0)), (GraphicsDashStyle)w.GetInt(1), (GraphicsDashCap)w.GetInt(2)) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWLINE:
                return engine.Graphics.DrawLine(engine.CanvasId(w.GetInt(0)), (int)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3), (int)w.GetInt(4)) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWTEXT:
                return engine.Graphics.DrawText(engine.CanvasId(w.GetInt(0)), w.GetStr(1), w.HasArg(2) ? (int)w.GetInt(2) : 0, w.HasArg(3) ? (int)w.GetInt(3) : 0) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWG:
                return engine.Graphics.DrawGraphics(
                    engine.CanvasId(w.GetInt(0)),
                    engine.CanvasId(w.GetInt(1)),
                    (int)w.GetInt(2),
                    (int)w.GetInt(3),
                    (int)w.GetInt(4),
                    (int)w.GetInt(5),
                    (int)w.GetInt(6),
                    (int)w.GetInt(7),
                    (int)w.GetInt(8),
                    (int)w.GetInt(9),
                    TryReadColorMatrix5x5(w, 10)) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWGWITHMASK:
                return engine.Graphics.DrawGraphicsWithMask(engine.CanvasId(w.GetInt(0)), engine.CanvasId(w.GetInt(1)), engine.CanvasId(w.GetInt(2)), (int)w.GetInt(3), (int)w.GetInt(4)) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWGWITHROTATE:
                return engine.Graphics.DrawGraphicsWithRotate(engine.CanvasId(w.GetInt(0)), engine.CanvasId(w.GetInt(1)), (float)w.GetInt(2), w.HasArg(3) ? (float)w.GetInt(3) : 0f, w.HasArg(4) ? (float)w.GetInt(4) : 0f) ? 1L : 0L;
            case BuiltinMethodKind.GROTATE:
                return engine.Graphics.Rotate(engine.CanvasId(w.GetInt(0)), (float)w.GetInt(1), w.HasArg(2) ? (float)w.GetInt(2) : 0f, w.HasArg(3) ? (float)w.GetInt(3) : 0f) ? 1L : 0L;
            case BuiltinMethodKind.GDRAWSPRITE:
            {
                string spriteName = engine.FindSprite(w.GetStr(1));
                long elapsedMs = engine.Sprites.TryGetDefinition(spriteName, out SpriteDefinition spriteDef) &&
                                 spriteDef.Frames.Count > 1
                    ? engine.Boundary.ReadElapsedAnimationMs(engine.ElapsedAnimationMs)
                    : 0L;
                return engine.Graphics.DrawSprite(
                    engine.CanvasId(w.GetInt(0)),
                    engine.Sprites,
                    spriteName,
                    w.HasArg(2) ? (int)w.GetInt(2) : 0,
                    w.HasArg(3) ? (int)w.GetInt(3) : 0,
                    w.HasArg(4) ? (int)w.GetInt(4) : null,
                    w.HasArg(5) ? (int)w.GetInt(5) : null,
                    TryReadColorMatrix5x5(w, 6),
                    elapsedMs) ? 1L : 0L;
            }
            case BuiltinMethodKind.GSAVE:
                return engine.SaveImage(engine.CanvasId(w.GetInt(0)), w.GetInt(1)) ? 1L : 0L;
            case BuiltinMethodKind.GLOAD:
                return engine.LoadImage(engine.CreateCanvasId(w.GetInt(0)), w.GetInt(1)) ? 1L : 0L;
            case BuiltinMethodKind.GSETCOLOR:
                return engine.Graphics.SetColor(engine.CanvasId(w.GetInt(0)), (uint)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3)) ? 1L : 0L;
            case BuiltinMethodKind.GGETCOLOR:
                return engine.Graphics.IsCreated(engine.CanvasId(w.GetInt(0)))
                    ? engine.Graphics.GetColor(engine.CanvasId(w.GetInt(0)), (int)w.GetInt(1), (int)w.GetInt(2))
                    : -1L;
            case BuiltinMethodKind.SPRITECREATE:
                return engine.Sprites.CreateSprite(
                    engine.OwnSprite(w.GetStr(0)),
                    engine.CanvasId(w.GetInt(1)),
                    engine.Graphics,
                    w.HasArg(2) ? (int)w.GetInt(2) : 0,
                    w.HasArg(3) ? (int)w.GetInt(3) : 0,
                    w.HasArg(4) ? (int)w.GetInt(4) : null,
                    w.HasArg(5) ? (int)w.GetInt(5) : null,
                    w.HasArg(6) ? (int)w.GetInt(6) : 0,
                    w.HasArg(7) ? (int)w.GetInt(7) : 0) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEANIMECREATE:
                return engine.Sprites.CreateAnimatedSprite(engine.OwnSprite(w.GetStr(0)), (int)w.GetInt(1), (int)w.GetInt(2)) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEANIMEADDFRAME:
                return engine.Sprites.AddAnimatedFrame(
                    engine.FindSprite(w.GetStr(0)),
                    engine.ShownCanvasId(w.GetInt(1)),
                    (int)w.GetInt(2),
                    (int)w.GetInt(3),
                    (int)w.GetInt(4),
                    (int)w.GetInt(5),
                    w.HasArg(6) ? (int)w.GetInt(6) : 0,
                    w.HasArg(7) ? (int)w.GetInt(7) : 0,
                    w.HasArg(8) ? (int)w.GetInt(8) : 100) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEWIDTH:
                return engine.Sprites.GetWidth(engine.FindSprite(w.GetStr(0)));
            case BuiltinMethodKind.SPRITEHEIGHT:
                return engine.Sprites.GetHeight(engine.FindSprite(w.GetStr(0)));
            case BuiltinMethodKind.SPRITEPOSX:
                return engine.Sprites.GetPosX(engine.FindSprite(w.GetStr(0)));
            case BuiltinMethodKind.SPRITEPOSY:
                return engine.Sprites.GetPosY(engine.FindSprite(w.GetStr(0)));
            case BuiltinMethodKind.SPRITESETPOS:
                return engine.Sprites.SetPos(engine.FindSprite(w.GetStr(0)), (int)w.GetInt(1), (int)w.GetInt(2)) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEMOVE:
                return engine.Sprites.Move(engine.FindSprite(w.GetStr(0)), (int)w.GetInt(1), (int)w.GetInt(2)) ? 1L : 0L;
            case BuiltinMethodKind.SPRITECREATED:
                return engine.Sprites.Exists(engine.OwnSprite(w.GetStr(0))) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEDISPOSE:
                return engine.Sprites.DisposeSprite(engine.OwnSprite(w.GetStr(0))) ? 1L : 0L;
            case BuiltinMethodKind.SPRITEDISPOSEALL:
            {
                int before = engine.Sprites.Count;
                engine.DisposeOwnSprites();
                return Math.Max(0, before - engine.Sprites.Count);
            }
            case BuiltinMethodKind.CBGCLEAR:
                engine.ConsoleBuffer.CbgClear();
                return 1L;
            case BuiltinMethodKind.CBGCLEARBUTTON:
                engine.ConsoleBuffer.CbgClearButtons();
                return 1L;
            case BuiltinMethodKind.CBGREMOVERANGE:
                engine.ConsoleBuffer.CbgRemoveRange((int)w.GetInt(0), (int)w.GetInt(1));
                return 1L;
            case BuiltinMethodKind.CBGSETG:
                engine.ConsoleBuffer.CbgSetGraphics(engine.ShownCanvasId(w.GetInt(0)), (int)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3));
                return 1L;
            case BuiltinMethodKind.CBGSETSPRITE:
                engine.ConsoleBuffer.CbgSetSprite(engine.ShownSprite(w.GetStr(0)), (int)w.GetInt(1), (int)w.GetInt(2), (int)w.GetInt(3));
                return 1L;
            case BuiltinMethodKind.CBGSETBUTTONSPRITE:
                engine.ConsoleBuffer.CbgSetButtonSprite(
                    (int)w.GetInt(0),
                    engine.ShownSprite(w.GetStr(1)),
                    engine.ShownSprite(w.GetStr(2)),
                    (int)w.GetInt(3),
                    (int)w.GetInt(4),
                    (int)w.GetInt(5),
                    w.HasArg(6) ? w.GetStr(6) : null);
                return 1L;
            case BuiltinMethodKind.CBGSETBMAPG:
                engine.ConsoleBuffer.CbgSetButtonMap(engine.ShownCanvasId(w.GetInt(0)));
                return 1L;
            case BuiltinMethodKind.CBGREMOVEBMAP:
                engine.ConsoleBuffer.CbgRemoveButtonMap();
                return 1L;

            // DataTable (20 Int methods)
            case BuiltinMethodKind.DT_CREATE: return EvalDataTableInt(engine, DataTableSubOp.Create, w);
            case BuiltinMethodKind.DT_EXIST: return EvalDataTableInt(engine, DataTableSubOp.Exist, w);
            case BuiltinMethodKind.DT_RELEASE: return EvalDataTableInt(engine, DataTableSubOp.Release, w);
            case BuiltinMethodKind.DT_NOCASE: return EvalDataTableInt(engine, DataTableSubOp.NoCase, w);
            case BuiltinMethodKind.DT_CLEAR: return EvalDataTableInt(engine, DataTableSubOp.Clear, w);
            case BuiltinMethodKind.DT_COLUMN_ADD: return EvalDataTableInt(engine, DataTableSubOp.ColumnAdd, w);
            case BuiltinMethodKind.DT_COLUMN_NAMES: return EvalDataTableInt(engine, DataTableSubOp.ColumnNames, w);
            case BuiltinMethodKind.DT_COLUMN_EXIST: return EvalDataTableInt(engine, DataTableSubOp.ColumnExist, w);
            case BuiltinMethodKind.DT_COLUMN_REMOVE: return EvalDataTableInt(engine, DataTableSubOp.ColumnRemove, w);
            case BuiltinMethodKind.DT_COLUMN_LENGTH: return EvalDataTableInt(engine, DataTableSubOp.ColumnLength, w);
            case BuiltinMethodKind.DT_ROW_ADD: return EvalDataTableInt(engine, DataTableSubOp.RowAdd, w);
            case BuiltinMethodKind.DT_ROW_SET: return EvalDataTableInt(engine, DataTableSubOp.RowSet, w);
            case BuiltinMethodKind.DT_ROW_REMOVE: return EvalDataTableInt(engine, DataTableSubOp.RowRemove, w);
            case BuiltinMethodKind.DT_ROW_LENGTH: return EvalDataTableInt(engine, DataTableSubOp.RowLength, w);
            case BuiltinMethodKind.DT_CELL_GET: return EvalDataTableInt(engine, DataTableSubOp.CellGet, w);
            case BuiltinMethodKind.DT_CELL_ISNULL: return EvalDataTableInt(engine, DataTableSubOp.CellIsNull, w);
            case BuiltinMethodKind.DT_CELL_SET: return EvalDataTableInt(engine, DataTableSubOp.CellSet, w);
            case BuiltinMethodKind.DT_SELECT: return EvalDataTableInt(engine, DataTableSubOp.Select, w);
            case BuiltinMethodKind.DT_FROMXML: return EvalDataTableInt(engine, DataTableSubOp.FromXml, w);

            // XML (17 Int methods)
            case BuiltinMethodKind.XML_DOCUMENT: return EvalXmlInt(engine, XmlSubOp.Document, w);
            case BuiltinMethodKind.XML_RELEASE: return EvalXmlInt(engine, XmlSubOp.Release, w);
            case BuiltinMethodKind.XML_EXIST: return EvalXmlInt(engine, XmlSubOp.Exist, w);
            case BuiltinMethodKind.XML_GET: return EvalXmlInt(engine, XmlSubOp.Get, w);
            case BuiltinMethodKind.XML_GET_BYNAME: return EvalXmlInt(engine, XmlSubOp.GetByName, w);
            case BuiltinMethodKind.XML_SET: return EvalXmlInt(engine, XmlSubOp.Set, w);
            case BuiltinMethodKind.XML_SET_BYNAME: return EvalXmlInt(engine, XmlSubOp.SetByName, w);
            case BuiltinMethodKind.XML_ADDNODE: return EvalXmlInt(engine, XmlSubOp.AddNode, w);
            case BuiltinMethodKind.XML_ADDNODE_BYNAME: return EvalXmlInt(engine, XmlSubOp.AddNodeByName, w);
            case BuiltinMethodKind.XML_REMOVENODE: return EvalXmlInt(engine, XmlSubOp.RemoveNode, w);
            case BuiltinMethodKind.XML_REMOVENODE_BYNAME: return EvalXmlInt(engine, XmlSubOp.RemoveNodeByName, w);
            case BuiltinMethodKind.XML_REPLACE: return EvalXmlInt(engine, XmlSubOp.Replace, w);
            case BuiltinMethodKind.XML_REPLACE_BYNAME: return EvalXmlInt(engine, XmlSubOp.ReplaceByName, w);
            case BuiltinMethodKind.XML_ADDATTRIBUTE: return EvalXmlInt(engine, XmlSubOp.AddAttribute, w);
            case BuiltinMethodKind.XML_ADDATTRIBUTE_BYNAME: return EvalXmlInt(engine, XmlSubOp.AddAttributeByName, w);
            case BuiltinMethodKind.XML_REMOVEATTRIBUTE: return EvalXmlInt(engine, XmlSubOp.RemoveAttribute, w);
            case BuiltinMethodKind.XML_REMOVEATTRIBUTE_BYNAME: return EvalXmlInt(engine, XmlSubOp.RemoveAttributeByName, w);

            // MAP (9 Int methods)
            case BuiltinMethodKind.MAP_CREATE: return EvalMapInt(engine, MapSubOp.Create, w);
            case BuiltinMethodKind.MAP_EXIST: return EvalMapInt(engine, MapSubOp.Exist, w);
            case BuiltinMethodKind.MAP_RELEASE: return EvalMapInt(engine, MapSubOp.Release, w);
            case BuiltinMethodKind.MAP_CLEAR: return EvalMapInt(engine, MapSubOp.Clear, w);
            case BuiltinMethodKind.MAP_SIZE: return EvalMapInt(engine, MapSubOp.Size, w);
            case BuiltinMethodKind.MAP_HAS: return EvalMapInt(engine, MapSubOp.Has, w);
            case BuiltinMethodKind.MAP_SET: return EvalMapInt(engine, MapSubOp.Set, w);
            case BuiltinMethodKind.MAP_REMOVE: return EvalMapInt(engine, MapSubOp.Remove, w);
            case BuiltinMethodKind.MAP_FROMXML: return EvalMapInt(engine, MapSubOp.FromXml, w);

            // SQLite Extensions (16 Int methods)
            case BuiltinMethodKind.SQL_CONNECTION_OPEN:
            case BuiltinMethodKind.SQL_CONNECT:
            case BuiltinMethodKind.SQL_CLOSE:
            case BuiltinMethodKind.SQL_DISCONNECT:
            case BuiltinMethodKind.SQL_EXECUTE_NONQUERY:
            case BuiltinMethodKind.SQL_EXECUTE_READER:
            case BuiltinMethodKind.SQL_EXECUTE_SCALAR_LONG:
            case BuiltinMethodKind.SQL_P_EXECUTE_NONQUERY:
            case BuiltinMethodKind.SQL_P_EXECUTE_READER:
            case BuiltinMethodKind.SQL_P_EXECUTE_SCALAR_LONG:
            case BuiltinMethodKind.SQL_READER_READ:
            case BuiltinMethodKind.SQL_READER_GET_LONG:
            case BuiltinMethodKind.SQL_READER_IS_NULL:
            case BuiltinMethodKind.SQL_READER_ISNULL:
            case BuiltinMethodKind.SQL_READER_CLOSE:
            case BuiltinMethodKind.SQL_IMPORT_MAP_XML:
                return EvalSqliteInt(engine, kind, w);

            // Extended Built-in Methods Returning Int (Config, Skip, Save/Var/Chara Data, HTML, Graphics, Input, Reflection, Dynamic)
            case BuiltinMethodKind.GETCONFIG:
                return engine.ResolveConfigInt(w.GetStr(0));

            case BuiltinMethodKind.TOINT:
                return EastAsianStringOps.ParseEmueraInt(w.GetStr(0), engine.Options.LanguageCodePage);

            case BuiltinMethodKind.EXISTVAR:
                return w.HasArg(1)
                    ? engine.ActiveDynamicEvaluator.VariableCellExists(engine, frame, w.GetStr(0), w.GetInt(1))
                    : engine.ActiveDynamicEvaluator.VariableExists(engine, frame, w.GetStr(0));

            case BuiltinMethodKind.GETVAR:
                return engine.ActiveDynamicEvaluator.GetVariableInt(engine, frame, w.GetStr(0));

            case BuiltinMethodKind.SETVAR:
                if (w.GetTag(1) == CallArgTag.Str)
                {
                    engine.ActiveDynamicEvaluator.SetVariableStr(engine, frame, w.GetStr(0), w.GetStr(1));
                }
                else
                {
                    engine.ActiveDynamicEvaluator.SetVariableInt(engine, frame, w.GetStr(0), w.GetInt(1));
                }

                return 1L;

            case BuiltinMethodKind.VARSETEX:
                return EvalVarSetEx(engine, frame, w);

            case BuiltinMethodKind.MOUSESKIP:
                return engine.Boundary.ReadSkipFlag(BoundarySkipKind.MouseSkip, engine.IsMouseSkip) ? 1L : 0L;

            case BuiltinMethodKind.MESSKIP:
                return (engine.IsSkipDisplay || engine.Boundary.ReadSkipFlag(BoundarySkipKind.MessageSkip, engine.IsMessageSkip)) ? 1L : 0L;

            case BuiltinMethodKind.CHKVARDATA:
            {
                long st = engine.CheckDatFile(w.GetStr(0), isCharaVar: false, out string msg);
                return SetResults0AndReturn(vars, msg, st);
            }

            case BuiltinMethodKind.CHKCHARADATA:
            {
                long st = engine.CheckDatFile(w.GetStr(0), isCharaVar: true, out string msg);
                return SetResults0AndReturn(vars, msg, st);
            }

            case BuiltinMethodKind.CHKGLOBALDATA:
            {
                long st = engine.CheckGlobalData(out string msg);
                return SetResults0AndReturn(vars, msg, st);
            }

            case BuiltinMethodKind.FIND_VARDATA:
                return CopyMatchesToSpan(engine.FindDatFiles(w.HasArg(0) ? w.GetStr(0) : "*", isCharaVar: false), vars.ResultsSpan);

            case BuiltinMethodKind.FIND_CHARADATA:
                return CopyMatchesToSpan(engine.FindDatFiles(w.HasArg(0) ? w.GetStr(0) : "*", isCharaVar: true), vars.ResultsSpan);

            case BuiltinMethodKind.SAVETEXT:
            {
                bool isIntNo = w.GetTag(1) != CallArgTag.Str;
                long fileNo = isIntNo ? w.GetInt(1) : -1L;
                string pathArg = isIntNo ? string.Empty : w.GetStr(1);
                bool forceSavDir = w.HasArg(2) && w.GetInt(2) != 0;
                bool forceUtf8 = w.HasArg(3) && w.GetInt(3) != 0;
                return engine.SaveTextFile(w.GetStr(0), isIntNo, fileNo, pathArg, forceSavDir, forceUtf8) ? 1L : 0L;
            }

            case BuiltinMethodKind.OUTPUTLOG:
            {
                string logFile = w.HasArg(0) ? w.GetStr(0) : string.Empty;
                bool hideTs = w.HasArg(1) && w.GetInt(1) != 0;
                return engine.WriteOutputLog(logFile, hideTs) ? 1L : 0L;
            }

            case BuiltinMethodKind.HTML_STRINGLINES:
                return HtmlPrintEngine.GetStringLines(
                    engine.ShownHtml(w.GetStr(0)),
                    (int)w.GetInt(1, engine.Viewport.LogicalWidth),
                    engine.Glyphs,
                    engine.Options.FontSize,
                    engine.CurrentFontName,
                    engine.Sprites,
                    expandTabs: engine.ConsoleBuffer.ExpandTabs,
                    buttonWrap: engine.ConsoleBuffer.ButtonWrap);

            case BuiltinMethodKind.SPRITEGETCOLOR:
                return engine.Sprites.GetColor(
                    engine.FindSprite(w.GetStr(0)),
                    (int)w.GetInt(1),
                    (int)w.GetInt(2),
                    engine.Graphics,
                    engine.Boundary.ReadElapsedAnimationMs(engine.ElapsedAnimationMs));

            case BuiltinMethodKind.GGETTEXTSIZE:
                return EvalGraphicsGetTextSize(engine, vars, w);

            case BuiltinMethodKind.SETANIMETIMER:
            {
                long interval = w.GetInt(0);
                if (interval < int.MinValue || interval > 32767)
                {
                    throw new ArgumentOutOfRangeException(null, EngineText.Of("diag.runtime.animetimer_range", interval));
                }

                engine.AnimeTimerIntervalMs = (int)interval;
                return 1L;
            }

            case BuiltinMethodKind.BITMAP_CACHE_ENABLE:
                engine.BitmapCacheEnabledForNextLine = w.HasArg(0) && w.GetInt(0) != 0;
                return 0L;

            case BuiltinMethodKind.GETKEY:
            {
                int vk = (int)w.GetInt(0);
                return engine.Boundary.ReadKeyState(vk, isTriggeredQuery: false, engine.IsKeyDown(vk)) ? 1L : 0L;
            }

            case BuiltinMethodKind.GETKEYTRIGGERED:
            {
                int vk = (int)w.GetInt(0);
                return engine.Boundary.ReadKeyState(vk, isTriggeredQuery: true, engine.ConsumeKeyTriggered(vk)) ? 1L : 0L;
            }

            case BuiltinMethodKind.MOUSEX:
                return engine.Boundary.ReadMouseCoordinate(isY: false, engine.MouseX);

            case BuiltinMethodKind.MOUSEY:
                return engine.Boundary.ReadMouseCoordinate(isY: true, engine.MouseY - engine.Viewport.LogicalHeight);

            case BuiltinMethodKind.ISACTIVE:
                return engine.Boundary.ReadWindowActive(engine.IsWindowActive) ? 1L : 0L;

            case BuiltinMethodKind.MOVETEXTBOX:
                engine.TextBoxBounds = ((int)w.GetInt(0), (int)w.GetInt(1), (int)w.GetInt(2));
                return 1L;

            case BuiltinMethodKind.RESUMETEXTBOX:
                engine.TextBoxBounds = null;
                return 1L;

            case BuiltinMethodKind.SETTEXTBOX:
                engine.TextBoxText = w.GetStr(0);
                return 1L;

            case BuiltinMethodKind.GETMEMORYUSAGE:
                return engine.Boundary.ReadMemoryUsageBytes();

            case BuiltinMethodKind.CLEARMEMORY:
                return EvalClearMemory();

            case BuiltinMethodKind.ISDEFINED:
                return EvalIsDefined(engine, frame.Owner, w.GetStr(0));

            case BuiltinMethodKind.ENUMFUNCBEGINSWITH:
                return EvalEnumFunctions(engine, frame.Owner, vars, w, EnumMatchAction.BeginsWith);

            case BuiltinMethodKind.ENUMFUNCENDSWITH:
                return EvalEnumFunctions(engine, frame.Owner, vars, w, EnumMatchAction.EndsWith);

            case BuiltinMethodKind.ENUMFUNCWITH:
                return EvalEnumFunctions(engine, frame.Owner, vars, w, EnumMatchAction.Contains);

            case BuiltinMethodKind.ENUMVARBEGINSWITH:
                return EvalEnumVariables(engine, frame.Owner, vars, w, EnumMatchAction.BeginsWith);

            case BuiltinMethodKind.ENUMVARENDSWITH:
                return EvalEnumVariables(engine, frame.Owner, vars, w, EnumMatchAction.EndsWith);

            case BuiltinMethodKind.ENUMVARWITH:
                return EvalEnumVariables(engine, frame.Owner, vars, w, EnumMatchAction.Contains);

            case BuiltinMethodKind.ENUMMACROBEGINSWITH:
                return EvalEnumMacros(engine, frame.Owner, vars, w, EnumMatchAction.BeginsWith);

            case BuiltinMethodKind.ENUMMACROENDSWITH:
                return EvalEnumMacros(engine, frame.Owner, vars, w, EnumMatchAction.EndsWith);

            case BuiltinMethodKind.ENUMMACROWITH:
                return EvalEnumMacros(engine, frame.Owner, vars, w, EnumMatchAction.Contains);

            case BuiltinMethodKind.ENUMFILES:
                return EvalEnumFiles(engine, vars, w);

            case BuiltinMethodKind.FLOWINPUT:
                engine.FlowInputDefaultInt = w.GetInt(0);
                engine.FlowInputEnabled = !w.HasArg(1) || w.GetInt(1) != 0;
                if (w.HasArg(2)) engine.FlowInputCanSkip = w.GetInt(2) != 0;
                if (w.HasArg(3)) engine.FlowInputForceSkip = w.GetInt(3) != 0;
                return 0L;

            case BuiltinMethodKind.FLOWINPUTS:
                engine.FlowInputStringEnabled = w.GetInt(0) != 0;
                if (w.HasArg(1)) engine.FlowInputDefaultStr = w.GetStr(1);
                return 0L;

            case BuiltinMethodKind.EXISTMETH:
                return engine.TryGetMethodFunction(w.GetStr(0), frame.Owner, out FunctionDescriptor? methDesc) && methDesc is not null
                    ? (methDesc.MethodReturnKind == VariableValueKind.Str ? 2L : 1L)
                    : 0L;

            case BuiltinMethodKind.GETMETH:
                return EvalGetMethInt(engine, frame, w);

            case BuiltinMethodKind.HOTKEY_STATE:
                if (w.HasArg(1))
                {
                    engine.SetHotkeyState((int)w.GetInt(0), w.GetInt(1));
                    return 0L;
                }

                return engine.GetHotkeyState((int)w.GetInt(0));

            case BuiltinMethodKind.HOTKEY_STATE_INIT:
                engine.InitHotkeyStates(w.HasArg(0) ? (int)w.GetInt(0) : 0);
                return 0L;

            case BuiltinMethodKind.HPR_HASINSTR:
                return engine.HasInstruction(w.GetStr(0), frame.Owner) ? 1L : 0L;

            case BuiltinMethodKind.HPR_ARGCOUNT:
                return frame.ArgumentCount;

            case BuiltinMethodKind.HPR_AUDIO_STATE:
                return EvalAudioState(engine, w);

            case BuiltinMethodKind.HPR_CFG_GET:
            case BuiltinMethodKind.HPR_HTTP:
            case BuiltinMethodKind.HPR_HTTP_STATUS:
            case BuiltinMethodKind.HPR_TASK_STATE:
                return EvalTaskInt(engine, kind, w);

            case BuiltinMethodKind.HPR_JSON_GET:
            case BuiltinMethodKind.HPR_JSON_TYPE:
            case BuiltinMethodKind.HPR_JSON_COUNT:
                return EvalTextInt(engine, kind, w);

            default:
                return 0L;
        }
    }

    private static long[,]? TryReadColorMatrix5x5(CallWindow w, int argIndex)
    {
        if (!w.HasArg(argIndex) || w.GetTag(argIndex) != CallArgTag.ByRef)
        {
            return null;
        }

        if (!w.TryResolveRefIntArray(
                argIndex,
                out ReadOnlySpan<long> span,
                out int rank,
                out int dim0,
                out int dim1,
                out int dim2,
                out int fixedIdx0))
        {
            return null;
        }

        int baseOffset;
        int rowStride;
        if (rank == 2)
        {
            if (dim0 < 5 || dim1 < 5)
            {
                return null;
            }

            baseOffset = 0;
            rowStride = dim1;
        }
        else if (rank == 3)
        {
            int slice = fixedIdx0 >= 0 ? fixedIdx0 : 0;
            if ((uint)slice >= (uint)dim0 || dim1 < 5 || dim2 < 5)
            {
                return null;
            }

            baseOffset = checked(slice * dim1 * dim2);
            rowStride = dim2;
        }
        else
        {
            return null;
        }

        if (baseOffset + (4 * rowStride) + 4 >= span.Length)
        {
            return null;
        }

        long[,] cm = new long[5, 5];
        for (int r = 0; r < 5; r++)
        {
            int rowBase = baseOffset + (r * rowStride);
            for (int c = 0; c < 5; c++)
            {
                cm[r, c] = span[rowBase + c];
            }
        }

        return cm;
    }
}
