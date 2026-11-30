using System.Text;
using OC.Assistant.Sdk;
using OC.Assistant.Sdk.Plugin;
using TwinCAT.TypeSystem;

namespace OC.Assistant.Twincat.Plugins.AdsClient;

/// <summary>
/// Connects to a PLC via ADS and exchanges all symbols with the attributes 'oc_read' and 'oc_write'.<br/>
/// 'oc_read' symbols are read from the PLC and written to the <see cref="PluginBase.OutputStructure"/>.<br/>
/// 'oc_write' symbols are written to the PLC with the data of the <see cref="PluginBase.InputStructure"/>.
/// </summary>
public class TcAdsClient : PluginBase
{
    [PluginParameter("ADS NetId")]
    private readonly string _netId = "local";

    [PluginParameter("ADS Port\nDefault 851")]
    private readonly ushort _port = 851;

    private readonly Client _adsClient = new();
    private Mappings _readMappings = Mappings.Empty;
    private Mappings _writeMappings = Mappings.Empty;

    /// <summary>
    /// Copies <see cref="Size"/> bytes between the sum buffer data and a plugin buffer.
    /// </summary>
    private readonly record struct ByteMapping(int DataOffset, int BufferOffset, int Size);

    /// <summary>
    /// Copies a single bit between the sum buffer data and a plugin buffer (BIT members of structs).
    /// </summary>
    private readonly record struct BitMapping(int DataBitOffset, int BufferBitOffset);

    private sealed record Mappings(ByteMapping[] Bytes, BitMapping[] Bits)
    {
        public static readonly Mappings Empty = new([], []);
        public int Count => Bytes.Length + Bits.Length;
    }

    protected override bool OnSave()
    {
        var client = new Client();
        try
        {
            client.Connect(_netId, _port);
            AddVariables(OutputStructure, client.ReadSymbols);
            AddVariables(InputStructure, client.WriteSymbols);
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(this, $"Can't load symbols from {_netId}:{_port}: {e.Message}");
            return false;
        }
        finally
        {
            client.Disconnect();
        }
    }

    protected override bool OnStart()
    {
        try
        {
            _adsClient.Connect(_netId, _port);
            _readMappings = CreateMappings(OutputStructure, _adsClient.ReadSymbols);
            _writeMappings = CreateMappings(InputStructure, _adsClient.WriteSymbols);
            Logger.LogInfo(this, $"Connected to {_netId}:{_port}, " +
                                 $"{_readMappings.Count} read and {_writeMappings.Count} write variables");
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(this, $"Can't connect to {_netId}:{_port}: {e.Message}");
            _adsClient.Disconnect();
            return false;
        }
    }

    protected override void OnUpdate()
    {
        try
        {
            var writeData = _adsClient.WriteData.Span;

            foreach (var mapping in _writeMappings.Bytes)
            {
                InputBuffer.AsSpan(mapping.BufferOffset, mapping.Size)
                    .CopyTo(writeData.Slice(mapping.DataOffset, mapping.Size));
            }

            foreach (var mapping in _writeMappings.Bits)
            {
                CopyBit(InputBuffer, mapping.BufferBitOffset, writeData, mapping.DataBitOffset);
            }

            _adsClient.Write();
            _adsClient.Read();

            var readData = _adsClient.ReadData.Span;

            foreach (var mapping in _readMappings.Bytes)
            {
                readData.Slice(mapping.DataOffset, mapping.Size)
                    .CopyTo(OutputBuffer.AsSpan(mapping.BufferOffset, mapping.Size));
            }

            foreach (var mapping in _readMappings.Bits)
            {
                CopyBit(readData, mapping.DataBitOffset, OutputBuffer, mapping.BufferBitOffset);
            }
        }
        catch (Exception e)
        {
            Logger.LogError(this, $"Communication with {_netId}:{_port} failed: {e.Message}");
            CancellationRequest();
        }
    }

    protected override void OnStop()
    {
        _adsClient.WriteNullData();
        _adsClient.Disconnect();
    }

    private static void CopyBit(ReadOnlySpan<byte> source, int sourceBit, Span<byte> target, int targetBit)
    {
        var mask = (byte)(1 << (targetBit % 8));
        if ((source[sourceBit / 8] & (1 << (sourceBit % 8))) != 0)
        {
            target[targetBit / 8] |= mask;
        }
        else
        {
            target[targetBit / 8] &= (byte)~mask;
        }
    }

    /// <summary>
    /// A single variable of the plugin structure and its position within the symbol data.
    /// </summary>
    /// <param name="Name">Variable name, derived from the instance path.</param>
    /// <param name="Type">Type of the variable or of the array elements.</param>
    /// <param name="ArraySize">No array when zero, otherwise size of the array.</param>
    /// <param name="DataBitOffset">Bit offset within <see cref="Client.ReadData"/> or <see cref="Client.WriteData"/>.</param>
    /// <param name="Size">Size in bytes, 0 for <see cref="TcType.Bit"/>.</param>
    private readonly record struct Leaf(string Name, TcType Type, int ArraySize, int DataBitOffset, int Size);

    /// <summary>
    /// Adds a variable for each element of each symbol, see <see cref="CollectLeaves"/>.
    /// </summary>
    private static void AddVariables(IIoStructure structure, IReadOnlyList<SymbolSlice> symbols)
    {
        foreach (var leaf in symbols.SelectMany(GetLeaves))
        {
            structure.AddVariable(leaf.Name, leaf.Type, leaf.ArraySize);
        }
    }

    /// <summary>
    /// Assigns each element of each symbol to the variable with the same name.
    /// Fails if the symbols have changed since the structures were built.
    /// </summary>
    private static Mappings CreateMappings(IIoStructure structure, IReadOnlyList<SymbolSlice> symbols)
    {
        var variables = structure.Variables.ToDictionary(x => x.Name);
        var leaves = symbols.SelectMany(GetLeaves).ToArray();

        if (variables.Count != leaves.Length)
        {
            throw new Exception("Symbols have changed, the plugin needs to be saved again");
        }

        var bytes = new List<ByteMapping>();
        var bits = new List<BitMapping>();

        foreach (var leaf in leaves)
        {
            if (!variables.TryGetValue(leaf.Name, out var variable))
            {
                throw new Exception($"Variable {leaf.Name} not found, the plugin needs to be saved again");
            }

            if (variable.Type != leaf.Type || variable.ArraySize != leaf.ArraySize)
            {
                throw new Exception($"Variable {leaf.Name} has changed, the plugin needs to be saved again");
            }

            if (leaf.Type == TcType.Bit)
            {
                bits.Add(new BitMapping(leaf.DataBitOffset, variable.BitOffset));
            }
            else
            {
                bytes.Add(new ByteMapping(leaf.DataBitOffset / 8, variable.BitOffset / 8, leaf.Size));
            }
        }

        return new Mappings(bytes.ToArray(), bits.ToArray());
    }

    private static IEnumerable<Leaf> GetLeaves(SymbolSlice slice)
    {
        var leaves = new List<Leaf>();
        CollectLeaves(slice.Symbol.InstancePath, slice.Symbol.DataType, slice.Symbol.ByteSize, slice.Offset * 8, leaves);
        return leaves;
    }

    /// <summary>
    /// Splits a symbol into variables:<br/>
    /// - primitive types and one-dimensional arrays of primitive types keep their type<br/>
    /// - BIT members of structs are added as <see cref="TcType.Bit"/><br/>
    /// - enums get the type of their base type<br/>
    /// - structs are split into their members, arrays of structs into their elements (recursive)<br/>
    /// - everything else (string, union, pointer, ...) is added as byte array
    /// </summary>
    private static void CollectLeaves(string path, IDataType? dataType, int byteSize, int bitOffset, List<Leaf> leaves)
    {
        var name = path; //ToVariableName(path);
        var resolved = dataType?.Resolve();

        if (IsBit(resolved))
        {
            leaves.Add(new Leaf(name, TcType.Bit, 0, bitOffset, 0));
            return;
        }

        if (byteSize <= 0 || bitOffset % 8 != 0) return;

        if (TryGetPrimitive(resolved, out var primitive) && primitive.BitSize() / 8 == byteSize)
        {
            leaves.Add(new Leaf(name, primitive, 0, bitOffset, byteSize));
            return;
        }

        switch (resolved)
        {
            case IStructType { AllMembers.Count: > 0 } structType:
                foreach (var member in structType.AllMembers)
                {
                    CollectLeaves($"{path}.{member.InstanceName}", member.DataType, member.ByteSize,
                        bitOffset + member.BitOffset, leaves);
                }
                return;

            case IArrayType arrayType:
                var elementType = arrayType.ElementType?.Resolve();
                var count = arrayType.Dimensions.ElementCount;
                if (count <= 0 || elementType is null || byteSize % count != 0) break;
                var elementSize = byteSize / count;

                // Array of primitives: one array variable
                if (arrayType.Dimensions.Count == 1 &&
                    TryGetPrimitive(elementType, out var element) &&
                    element.BitSize() / 8 == elementSize)
                {
                    leaves.Add(new Leaf(name, element, count, bitOffset, byteSize));
                    return;
                }

                // Array of structs, enums, multidimensional arrays, ...: one entry per element
                var index = 0;
                foreach (var indices in GetIndices(arrayType.Dimensions))
                {
                    CollectLeaves($"{path}[{string.Join(",", indices)}]", elementType, elementSize,
                        bitOffset + index++ * elementSize * 8, leaves);
                }
                return;
        }

        leaves.Add(new Leaf(name, TcType.Byte, byteSize, bitOffset, byteSize));
    }

    /// <summary>
    /// All index combinations of an array in memory order (last dimension changes fastest).
    /// </summary>
    private static IEnumerable<int[]> GetIndices(IDimensionCollection dimensions)
    {
        var dims = dimensions.ToArray();
        var indices = dims.Select(d => d.LowerBound).ToArray();
        var count = dimensions.ElementCount;

        for (var n = 0; n < count; n++)
        {
            yield return (int[])indices.Clone();

            for (var d = dims.Length - 1; d >= 0; d--)
            {
                if (++indices[d] < dims[d].LowerBound + dims[d].ElementCount) break;
                indices[d] = dims[d].LowerBound;
            }
        }
    }

    private static bool IsBit(IDataType? dataType)
    {
        return dataType is { Category: DataTypeCategory.Primitive, IsBitType: true };
    }

    private static bool TryGetPrimitive(IDataType? dataType, out TcType type)
    {
        type = TcType.Unknown;
        if (dataType is IEnumType enumType) dataType = enumType.BaseType?.Resolve();
        if (dataType is null || dataType.Category != DataTypeCategory.Primitive) return false;
        if (!Enum.TryParse(dataType.Name, true, out type)) return false;
        return type is not (TcType.Bit or TcType.Unknown);
    }
}
