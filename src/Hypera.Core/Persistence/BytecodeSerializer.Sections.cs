using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using Hypera.Bytecode;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Diagnostics;

namespace Hypera.Persistence;

public static partial class BytecodeSerializer
{
    private static void WriteCompilerOptions(BinaryWriter w, CompilerOptions o)
    {
        uint flags = 0;
        if (o.IgnoreCase) flags |= 1u << 0;
        if (o.CompatiFunctionNoIgnoreCase) flags |= 1u << 1;
        if (o.SystemAllowFullSpace) flags |= 1u << 2;
        if (o.SystemIgnoreTripleSymbol) flags |= 1u << 3;
        if (o.CompatiErrorLine) flags |= 1u << 4;
        if (o.CompatiRAND) flags |= 1u << 5;
        if (o.CompatiCALLNAME) flags |= 1u << 6;
        if (o.CompatiFuncArgOptional) flags |= 1u << 7;
        if (o.CompatiFuncArgAutoConvert) flags |= 1u << 8;
        if (o.CompatiSPChara) flags |= 1u << 9;
        if (o.CompatiCallEvent) flags |= 1u << 10;
        if (o.CompatiLinefeedAs1739) flags |= 1u << 11;
        if (o.TimesNotRigorousCalculation) flags |= 1u << 12;
        if (o.SystemNoTarget) flags |= 1u << 13;
        if (o.SystemIgnoreStringSet) flags |= 1u << 14;
        if (o.IgnoreUncalledFunction) flags |= 1u << 15;
        if (o.AllowFunctionOverloading) flags |= 1u << 16;
        if (o.WarnFunctionOverloading) flags |= 1u << 17;
        if (o.WarnNormalFunctionOverloading) flags |= 1u << 18;
        if (o.CheckDuplicateIdentifier) flags |= 1u << 19;
        if (o.UseRenameFile) flags |= 1u << 20;
        if (o.UseReplaceFile) flags |= 1u << 21;
        if (o.SearchSubdirectory) flags |= 1u << 22;
        if (o.SortWithFilename) flags |= 1u << 23;
        if (o.UseERD) flags |= 1u << 24;
        if (o.VarsizeDimConfig) flags |= 1u << 25;
        if (o.UseScopedVariableInstruction) flags |= 1u << 26;
        if (o.UseNewRandom) flags |= 1u << 27;
        if (o.UseButtonFocusBackgroundColor) flags |= 1u << 28;
        if (o.IncludeDotDirectories) flags |= 1u << 29;
        flags |= ((uint)o.FunctionNotFoundWarning & 0x3u) << 30;

        w.Write(flags);
        byte reduceArgWire = o.ReduceArgumentOnLoad switch
        {
            ReduceArgumentOnLoadFlag.ONCE => 1,
            ReduceArgumentOnLoadFlag.YES => 2,
            _ => 0,
        };
        byte modeByte = (byte)(((byte)o.SifBlankLineBehavior & 0x03)
            | ((reduceArgWire & 0x03) << 2)
            | (o.SkiaRealNumericProfile ? (1 << 4) : 0));
        w.Write(modeByte);
        WriteUtf8String(w, o.ReplaceContinuationBR);
    }

    private static CompilerOptions ReadCompilerOptions(BinaryReader r, BytecodeReadOptions opts)
    {
        uint flags = r.ReadUInt32();
        byte modeByte = r.ReadByte();
        var sifBehavior = (SifBlankLineBehavior)(modeByte & 0x03);
        ReduceArgumentOnLoadFlag reduceArgOnLoad = ((modeByte >> 2) & 0x03) switch
        {
            1 => ReduceArgumentOnLoadFlag.ONCE,
            2 => ReduceArgumentOnLoadFlag.YES,
            _ => ReduceArgumentOnLoadFlag.NO,
        };
        bool skiaRealNumericProfile = (modeByte & (1 << 4)) != 0;
        string continuationBr = ReadUtf8String(r, opts);

        return new CompilerOptions
        {
            IgnoreCase = (flags & (1u << 0)) != 0,
            CompatiFunctionNoIgnoreCase = (flags & (1u << 1)) != 0,
            SystemAllowFullSpace = (flags & (1u << 2)) != 0,
            SystemIgnoreTripleSymbol = (flags & (1u << 3)) != 0,
            CompatiErrorLine = (flags & (1u << 4)) != 0,
            CompatiRAND = (flags & (1u << 5)) != 0,
            CompatiCALLNAME = (flags & (1u << 6)) != 0,
            CompatiFuncArgOptional = (flags & (1u << 7)) != 0,
            CompatiFuncArgAutoConvert = (flags & (1u << 8)) != 0,
            CompatiSPChara = (flags & (1u << 9)) != 0,
            CompatiCallEvent = (flags & (1u << 10)) != 0,
            CompatiLinefeedAs1739 = (flags & (1u << 11)) != 0,
            TimesNotRigorousCalculation = (flags & (1u << 12)) != 0,
            SystemNoTarget = (flags & (1u << 13)) != 0,
            SystemIgnoreStringSet = (flags & (1u << 14)) != 0,
            IgnoreUncalledFunction = (flags & (1u << 15)) != 0,
            AllowFunctionOverloading = (flags & (1u << 16)) != 0,
            WarnFunctionOverloading = (flags & (1u << 17)) != 0,
            WarnNormalFunctionOverloading = (flags & (1u << 18)) != 0,
            CheckDuplicateIdentifier = (flags & (1u << 19)) != 0,
            UseRenameFile = (flags & (1u << 20)) != 0,
            UseReplaceFile = (flags & (1u << 21)) != 0,
            SearchSubdirectory = (flags & (1u << 22)) != 0,
            SortWithFilename = (flags & (1u << 23)) != 0,
            UseERD = (flags & (1u << 24)) != 0,
            VarsizeDimConfig = (flags & (1u << 25)) != 0,
            UseScopedVariableInstruction = (flags & (1u << 26)) != 0,
            UseNewRandom = (flags & (1u << 27)) != 0,
            UseButtonFocusBackgroundColor = (flags & (1u << 28)) != 0,
            IncludeDotDirectories = (flags & (1u << 29)) != 0,
            FunctionNotFoundWarning = (DisplayWarningFlag)((flags >> 30) & 0x3u),
            ReduceArgumentOnLoad = reduceArgOnLoad,
            SkiaRealNumericProfile = skiaRealNumericProfile,
            SifBlankLineBehavior = sifBehavior,
            ReplaceContinuationBR = continuationBr,
        };
    }

    private static void WriteReplaceConfig(BinaryWriter w, ReplaceConfiguration c)
    {
        WriteUtf8String(w, c.MoneyLabel);
        w.Write(c.MoneyFirst);
        WriteUtf8String(w, c.LoadLabel);
        w.Write(c.MaxShopItem);
        WriteUtf8String(w, c.DrawLineString);
        w.Write((ushort)c.BarChar1);
        w.Write((ushort)c.BarChar2);
        WriteUtf8String(w, c.TitleMenuString0);
        WriteUtf8String(w, c.TitleMenuString1);
        w.Write(c.ComAbleDefault);
        WriteLongList(w, c.StainDefault);
        WriteUtf8String(w, c.TimeupLabel);
        WriteLongList(w, c.ExpLvDef);
        WriteLongList(w, c.PalamLvDef);
        w.Write(c.PbandDef);
        w.Write(c.RelationDef);
    }

    private static ReplaceConfiguration ReadReplaceConfig(BinaryReader r, BytecodeReadOptions opts)
    {
        string moneyLabel = ReadUtf8String(r, opts);
        bool moneyFirst = r.ReadBoolean();
        string loadLabel = ReadUtf8String(r, opts);
        int maxShopItem = r.ReadInt32();
        string drawLineString = ReadUtf8String(r, opts);
        char barChar1 = (char)r.ReadUInt16();
        char barChar2 = (char)r.ReadUInt16();
        string title0 = ReadUtf8String(r, opts);
        string title1 = ReadUtf8String(r, opts);
        int comAbleDefault = r.ReadInt32();
        long[] stainDef = ReadLongList(r, opts);
        string timeupLabel = ReadUtf8String(r, opts);
        long[] expLvDef = ReadLongList(r, opts);
        long[] palamLvDef = ReadLongList(r, opts);
        long pbandDef = r.ReadInt64();
        long relationDef = r.ReadInt64();

        return new ReplaceConfiguration
        {
            MoneyLabel = moneyLabel,
            MoneyFirst = moneyFirst,
            LoadLabel = loadLabel,
            MaxShopItem = maxShopItem,
            DrawLineString = drawLineString,
            BarChar1 = barChar1,
            BarChar2 = barChar2,
            TitleMenuString0 = title0,
            TitleMenuString1 = title1,
            ComAbleDefault = comAbleDefault,
            StainDefault = stainDef,
            TimeupLabel = timeupLabel,
            ExpLvDef = expLvDef,
            PalamLvDef = palamLvDef,
            PbandDef = pbandDef,
            RelationDef = relationDef,
        };
    }

    private static void WriteFunctionDescriptor(BinaryWriter w, FunctionDescriptor f)
    {
        w.Write(f.FunctionId);
        WriteUtf8String(w, f.Name);
        w.Write(f.EntryPc);
        w.Write(f.InstructionCount);
        w.Write(f.IntRegisterCount);
        w.Write(f.StrRegisterCount);
        w.Write(f.IsMethodFunction);
        w.Write(f.MethodReturnKind.HasValue ? (byte)f.MethodReturnKind.Value : (byte)0xFF);
        w.Write((byte)f.EventFlags);

        w.Write(f.Parameters.Length);
        foreach (FunctionParameterDescriptor p in f.Parameters)
        {
            WriteUtf8String(w, p.Name);
            w.Write((byte)p.ValueKind);
            w.Write(p.IsByRef);
            w.Write(p.RegisterOrSlotIndex);
            w.Write(p.HasDefaultValue);
            w.Write(p.DefaultIntValue);
            w.Write(p.DefaultStrValue is not null);
            if (p.DefaultStrValue is not null)
            {
                WriteUtf8String(w, p.DefaultStrValue);
            }
        }

        w.Write(f.LocalVariables.Length);
        foreach (VariableSlotDescriptor local in f.LocalVariables)
        {
            WriteVariableSlot(w, local);
        }
    }

    private static FunctionDescriptor ReadFunctionDescriptor(BinaryReader r, BytecodeReadOptions opts)
    {
        Stream stream = r.BaseStream;
        int id = r.ReadInt32();
        string name = ReadUtf8String(r, opts);
        int entryPc = r.ReadInt32();
        int insnCount = r.ReadInt32();
        ushort intRegCount = r.ReadUInt16();
        ushort strRegCount = r.ReadUInt16();
        if (intRegCount > opts.MaxRegisterCount || strRegCount > opts.MaxRegisterCount)
        {
            throw new InvalidDataException(
                $"Function '{name}' register count (int={intRegCount}, str={strRegCount}) exceeds MaxRegisterCount ({opts.MaxRegisterCount}).");
        }

        bool isMethod = r.ReadBoolean();
        byte retKindByte = r.ReadByte();
        VariableValueKind? retKind = retKindByte == 0xFF ? null : (VariableValueKind)retKindByte;
        var eventFlags = (EventDirectiveFlags)r.ReadByte();

        int paramCount = ValidateCount(r.ReadInt32(), opts.MaxParametersPerFunction, stream, MinParameterBytes, "FunctionParameterCount");
        var parameters = CreateSafeBuilder<FunctionParameterDescriptor>(paramCount, stream.CanSeek);
        for (int i = 0; i < paramCount; i++)
        {
            string pName = ReadUtf8String(r, opts);
            var pKind = (VariableValueKind)r.ReadByte();
            bool isByRef = r.ReadBoolean();
            int regIndex = r.ReadInt32();
            bool hasDefault = r.ReadBoolean();
            long defInt = r.ReadInt64();
            bool hasDefStr = r.ReadBoolean();
            string? defStr = hasDefStr ? ReadUtf8String(r, opts) : null;
            parameters.Add(new FunctionParameterDescriptor(pName, pKind, isByRef, regIndex, hasDefault, defInt, defStr));
        }

        int localCount = ValidateCount(r.ReadInt32(), opts.MaxLocalVariablesPerFunction, stream, MinVariableSlotBytes, "FunctionLocalVariableCount");
        var locals = CreateSafeBuilder<VariableSlotDescriptor>(localCount, stream.CanSeek);
        for (int i = 0; i < localCount; i++)
        {
            locals.Add(ReadVariableSlot(r, opts));
        }

        return new FunctionDescriptor(
            id,
            name,
            entryPc,
            insnCount,
            intRegCount,
            strRegCount,
            isMethod,
            retKind,
            eventFlags,
            parameters.ToImmutable(),
            locals.ToImmutable());
    }

    private static void WriteVariableSlot(BinaryWriter w, VariableSlotDescriptor v)
    {
        w.Write(v.SlotId);
        WriteUtf8String(w, v.Name);
        w.Write((byte)v.ValueKind);
        w.Write((byte)v.Scope);
        w.Write(v.Dimensions.Length);
        foreach (int dim in v.Dimensions)
        {
            w.Write(dim);
        }

        bool hasDefaults = (v.ValueKind is VariableValueKind.Int or VariableValueKind.Real && !v.DefaultIntValues.IsDefaultOrEmpty)
            || (v.ValueKind == VariableValueKind.Str && !v.DefaultStrValues.IsDefaultOrEmpty);

        byte flags = 0;
        if (v.IsCharaData) flags |= 1 << 0;
        if (v.IsSavedata) flags |= 1 << 1;
        if (v.IsGlobal) flags |= 1 << 2;
        if (v.IsConst) flags |= 1 << 3;
        if (hasDefaults) flags |= 1 << 4;
        w.Write(flags);

        if (hasDefaults)
        {
            if (v.ValueKind is VariableValueKind.Int or VariableValueKind.Real)
            {
                w.Write(v.DefaultIntValues.Length);
                foreach (long defVal in v.DefaultIntValues)
                {
                    w.Write(defVal);
                }
            }
            else
            {
                w.Write(v.DefaultStrValues.Length);
                foreach (string defVal in v.DefaultStrValues)
                {
                    WriteUtf8String(w, defVal ?? string.Empty);
                }
            }
        }
    }

    private static VariableSlotDescriptor ReadVariableSlot(BinaryReader r, BytecodeReadOptions opts)
    {
        Stream stream = r.BaseStream;
        int slotId = r.ReadInt32();
        string name = ReadUtf8String(r, opts);
        var valueKind = (VariableValueKind)r.ReadByte();
        var scope = (VariableScopeKind)r.ReadByte();
        int dimCount = ValidateCount(r.ReadInt32(), opts.MaxArrayDimensions, stream, sizeof(int), "VariableDimensionsCount");
        var dims = CreateSafeBuilder<int>(dimCount, stream.CanSeek);
        for (int i = 0; i < dimCount; i++)
        {
            dims.Add(r.ReadInt32());
        }

        byte flags = r.ReadByte();
        ImmutableArray<long> defaultInts = default;
        ImmutableArray<string> defaultStrs = default;
        if ((flags & (1 << 4)) != 0)
        {
            if (valueKind is VariableValueKind.Int or VariableValueKind.Real)
            {
                int defCount = ValidateCount(r.ReadInt32(), opts.MaxDefaultValueCount, stream, sizeof(long), "DefaultIntValuesCount");
                var arr = CreateSafeBuilder<long>(defCount, stream.CanSeek);
                for (int i = 0; i < defCount; i++)
                {
                    arr.Add(r.ReadInt64());
                }

                defaultInts = arr.ToImmutable();
            }
            else
            {
                int defCount = ValidateCount(r.ReadInt32(), opts.MaxDefaultValueCount, stream, sizeof(uint), "DefaultStrValuesCount");
                var arr = CreateSafeBuilder<string>(defCount, stream.CanSeek);
                for (int i = 0; i < defCount; i++)
                {
                    arr.Add(ReadUtf8String(r, opts));
                }

                defaultStrs = arr.ToImmutable();
            }
        }

        return new VariableSlotDescriptor(
            slotId,
            name,
            valueKind,
            scope,
            dims.ToImmutable(),
            IsCharaData: (flags & (1 << 0)) != 0,
            IsSavedata: (flags & (1 << 1)) != 0,
            IsGlobal: (flags & (1 << 2)) != 0,
            IsConst: (flags & (1 << 3)) != 0,
            DefaultIntValues: defaultInts,
            DefaultStrValues: defaultStrs);
    }

    private static void WriteSourceMap(BinaryWriter w, SourceMap map)
    {
        w.Write(map.Files.Count);
        foreach (SourceFileEntry file in map.Files)
        {
            w.Write(file.FileId);
            WriteUtf8String(w, file.VirtualPath);
            WriteUtf8String(w, file.DisplayName);
        }

        w.Write(map.Runs.Count);
        foreach (SourceMapRun run in map.Runs)
        {
            w.Write(run.StartPc);
            w.Write(run.FileId);
            w.Write(run.LineNo);
        }
    }

    private static SourceMap ReadSourceMap(
        BinaryReader r,
        BytecodeReadOptions opts,
        Action? maybeReportProgress = null,
        CancellationToken cancellationToken = default)
    {
        Stream stream = r.BaseStream;
        int fileCount = ValidateCount(r.ReadInt32(), opts.MaxSourceFileCount, stream, MinSourceFileBytes, "SourceFileCount");
        var filesList = new List<SourceFileEntry>(stream.CanSeek ? fileCount : Math.Min(fileCount, NonSeekableInitialCapacityCap));
        for (int i = 0; i < fileCount; i++)
        {
            int id = r.ReadInt32();
            string vpath = ReadUtf8String(r, opts);
            string display = ReadUtf8String(r, opts);
            filesList.Add(new SourceFileEntry(id, vpath, display));
        }

        int runCount = ValidateCount(r.ReadInt32(), opts.MaxSourceMapRunCount, stream, MinSourceRunBytes, "SourceMapRunCount");
        var runsList = new List<SourceMapRun>(stream.CanSeek ? runCount : Math.Min(runCount, NonSeekableInitialCapacityCap));
        for (int i = 0; i < runCount; i++)
        {
            int startPc = r.ReadInt32();
            int fileId = r.ReadInt32();
            int lineNo = r.ReadInt32();
            runsList.Add(new SourceMapRun(startPc, fileId, lineNo));
            if ((i & 0x3FFF) == 0x3FFF)
            {
                cancellationToken.ThrowIfCancellationRequested();
                maybeReportProgress?.Invoke();
            }
        }

        return new SourceMap(filesList.ToArray(), runsList.ToArray());
    }

    private static void WriteUtf8String(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        w.Write((uint)bytes.Length);
        w.Write(bytes);
    }

    private static string ReadUtf8String(BinaryReader r, BytecodeReadOptions opts)
    {
        uint len = r.ReadUInt32();
        if (len == 0)
        {
            return string.Empty;
        }

        if (len > (uint)opts.MaxStringByteLength)
        {
            throw new InvalidDataException(
                $"UTF-8 string byte length {len} exceeds MaxStringByteLength ({opts.MaxStringByteLength}) in .heb module.");
        }

        Stream stream = r.BaseStream;
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (len > remaining)
            {
                throw new InvalidDataException(
                    $"Truncated UTF-8 string in .heb module (declared {len} bytes, only {Math.Max(0L, remaining)} remain).");
            }

            byte[] exactBytes = new byte[(int)len];
            try
            {
                stream.ReadExactly(exactBytes);
            }
            catch (EndOfStreamException ex)
            {
                throw new InvalidDataException("Truncated UTF-8 string in .heb module.", ex);
            }

            return Encoding.UTF8.GetString(exactBytes);
        }

        // Non-seekable bounded chunk read so forged large length prefixes cannot trigger immediate OOM.
        int targetLen = (int)len;
        const int ChunkSize = 64 * 1024;
        using var ms = new MemoryStream(Math.Min(targetLen, ChunkSize));
        byte[] chunk = ArrayPool<byte>.Shared.Rent(Math.Min(targetLen, ChunkSize));
        try
        {
            int remaining = targetLen;
            while (remaining > 0)
            {
                int read = stream.Read(chunk, 0, Math.Min(remaining, chunk.Length));
                if (read == 0)
                {
                    throw new InvalidDataException("Truncated UTF-8 string in .heb module.");
                }

                ms.Write(chunk, 0, read);
                remaining -= read;
            }

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static void WriteLongList(BinaryWriter w, IReadOnlyList<long> values)
    {
        w.Write(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            w.Write(values[i]);
        }
    }

    private static long[] ReadLongList(BinaryReader r, BytecodeReadOptions opts)
    {
        Stream stream = r.BaseStream;
        int count = ValidateCount(r.ReadInt32(), opts.MaxLongListCount, stream, sizeof(long), "ReplaceConfigLongList");
        var list = new List<long>(stream.CanSeek ? count : Math.Min(count, NonSeekableInitialCapacityCap));
        for (int i = 0; i < count; i++)
        {
            list.Add(r.ReadInt64());
        }

        return list.ToArray();
    }
}
