using System.Buffers.Binary;
using TwinCAT;
using TwinCAT.Ads;
using TwinCAT.Ads.TypeSystem;

namespace OC.Assistant.Twincat.Plugins.AdsClient;

/// <summary>
/// Position of a symbol within <see cref="Client.ReadData"/> or <see cref="Client.WriteData"/>.
/// </summary>
public readonly record struct SymbolSlice(IAdsSymbol Symbol, int Offset)
{
    public int Size => Symbol.ByteSize;
}

/// <summary>
/// Reads all symbols with the attribute 'oc_read' and writes all symbols with the attribute 'oc_write',
/// independent of their memory area (%I, %Q, %M or plain PLC memory).<br/>
/// Symbols are merged into contiguous address blocks, which are transferred with
/// ADS sum commands (max. 500 blocks per request).
/// </summary>
public class Client
{
    /// <summary>ADS sum command: read multiple (IG/IO/Length) entries in one request.</summary>
    private const uint ADSIGRP_SUMUP_READ = 0xF080;

    /// <summary>ADS sum command: write multiple (IG/IO/Length/Data) entries in one request.</summary>
    private const uint ADSIGRP_SUMUP_WRITE = 0xF081;

    private const string ATTRIBUTE_READ = "oc_read";
    private const string ATTRIBUTE_WRITE = "oc_write";

    /// <summary>
    /// IndexGroups with bit addressing (%IX, %QX, %MX). Their IndexOffset is a bit offset
    /// and can't be merged with byte addressed symbols, so they are not supported.
    /// </summary>
    private static readonly HashSet<uint> BitIndexGroups = [0xF021, 0xF031, 0x4021];

    /// <summary>Size of one sub-command header (IndexGroup, IndexOffset, Length).</summary>
    private const int HEADER_SIZE = 12;

    /// <summary>Size of one sub-command result (ADS error code).</summary>
    private const int RESULT_SIZE = 4;

    /// <summary>Maximum number of sub-commands per sum command, recommended by Beckhoff.</summary>
    private const int MAX_SUM_ENTRIES = 500;

    /// <summary>
    /// Maximum gap in bytes between two symbols to still read them in one block.
    /// Reading unused bytes is harmless and cheaper than an additional sub-command.
    /// </summary>
    private const int MAX_READ_GAP = 32;

    /// <summary>
    /// Writing must never touch bytes in between symbols, as they belong to other
    /// variables of the PLC. Only adjacent or overlapping symbols are merged.
    /// </summary>
    private const int MAX_WRITE_GAP = 0;

    private readonly List<SymbolSlice> _readSymbols = [];
    private readonly List<SymbolSlice> _writeSymbols = [];
    private readonly List<Chunk> _readChunks = [];
    private readonly List<Chunk> _writeChunks = [];
    private byte[] _readData = [];
    private byte[] _writeData = [];
    private TwinCAT.Ads.AdsClient? _adsClient;

    public bool IsConnected { get; private set; }

    /// <summary>
    /// Data of all 'oc_read' symbols, updated by <see cref="Read"/>.
    /// Use <see cref="ReadSymbols"/> to locate a symbol.
    /// </summary>
    public Memory<byte> ReadData => _readData;

    /// <summary>
    /// Data of all 'oc_write' symbols, sent by <see cref="Write"/>.
    /// Use <see cref="WriteSymbols"/> to locate a symbol.
    /// </summary>
    public Memory<byte> WriteData => _writeData;

    /// <summary>
    /// 'oc_read' symbols and their position in <see cref="ReadData"/>, sorted by address.
    /// </summary>
    public IReadOnlyList<SymbolSlice> ReadSymbols => _readSymbols;

    /// <summary>
    /// 'oc_write' symbols and their position in <see cref="WriteData"/>, sorted by address.
    /// </summary>
    public IReadOnlyList<SymbolSlice> WriteSymbols => _writeSymbols;

    /// <summary>
    /// Connects to the PLC and loads all 'oc_read' and 'oc_write' symbols.
    /// </summary>
    public void Connect(string netId, int port, int timeout = 2000)
    {
        Disconnect();

        _adsClient = new TwinCAT.Ads.AdsClient();
        _adsClient.Timeout = timeout;

        if (string.IsNullOrWhiteSpace(netId) || netId.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            _adsClient.Connect(port);
        }
        else
        {
            _adsClient.Connect(netId, port);
        }

        if (!_adsClient.IsConnected)
        {
            throw new Exception($"TcAds Client can't connect to {netId}:{port}");
        }

        Initialize();
        IsConnected = true;
    }

    /// <summary>
    /// Disconnects from the PLC. Does not change any PLC values, see <see cref="WriteNullData"/>.
    /// </summary>
    public void Disconnect()
    {
        IsConnected = false;
        _readSymbols.Clear();
        _writeSymbols.Clear();
        _readChunks.Clear();
        _writeChunks.Clear();
        _readData = [];
        _writeData = [];
        _adsClient?.Disconnect();
        _adsClient?.Dispose();
        _adsClient = null;
    }

    /// <summary>
    /// Reads all 'oc_read' symbols into <see cref="ReadData"/>.
    /// </summary>
    public void Read()
    {
        if (!CanCommunicate()) return;

        foreach (var chunk in _readChunks)
        {
            _adsClient!.ReadWrite(ADSIGRP_SUMUP_READ, (uint)chunk.Blocks.Length, chunk.Response, chunk.Request);
            ThrowOnSubCommandError(chunk);
            chunk.Response.AsSpan(chunk.Blocks.Length * RESULT_SIZE).CopyTo(_readData.AsSpan(chunk.DataOffset, chunk.DataLength));
        }
    }

    /// <summary>
    /// Writes <see cref="WriteData"/> to all 'oc_write' symbols.
    /// </summary>
    public void Write()
    {
        if (!CanCommunicate()) return;

        foreach (var chunk in _writeChunks)
        {
            _writeData.AsSpan(chunk.DataOffset, chunk.DataLength).CopyTo(chunk.Request.AsSpan(chunk.Blocks.Length * HEADER_SIZE));
            _adsClient!.ReadWrite(ADSIGRP_SUMUP_WRITE, (uint)chunk.Blocks.Length, chunk.Response, chunk.Request);
            ThrowOnSubCommandError(chunk);
        }
    }

    private bool CanCommunicate() => IsConnected && _adsClient is { IsConnected: true };

    private void Initialize()
    {
        var settings = new SymbolLoaderSettings(SymbolsLoadMode.Flat);
        var symbolLoader = (IAdsSymbolLoader)SymbolLoaderFactory.Create(_adsClient!, settings);
        var symbols = symbolLoader.Symbols;

        if (symbols.Count == 0)
        {
            throw new Exception("SymbolLoader.Symbols.Count = 0!");
        }

        var readSymbols = new List<IAdsSymbol>();
        var writeSymbols = new List<IAdsSymbol>();

        foreach (var symbol in symbols)
        {
            var isRead = symbol.Attributes.TryGetAttribute(ATTRIBUTE_READ, out _);
            var isWrite = symbol.Attributes.TryGetAttribute(ATTRIBUTE_WRITE, out _);
            if (!isRead && !isWrite) continue;
            if (symbol is not IAdsSymbol { ByteSize: > 0 } adsSymbol) continue;

            if (BitIndexGroups.Contains(adsSymbol.IndexGroup))
            {
                throw new NotSupportedException(
                    $"Symbol {adsSymbol.InstancePath} is bit addressed (IndexGroup 0x{adsSymbol.IndexGroup:X}), which is not supported");
            }

            if (isRead) readSymbols.Add(adsSymbol);
            if (isWrite) writeSymbols.Add(adsSymbol);
        }

        var readBlocks = BuildBlocks(readSymbols, MAX_READ_GAP, _readSymbols, out var readSize);
        var writeBlocks = BuildBlocks(writeSymbols, MAX_WRITE_GAP, _writeSymbols, out var writeSize);

        _readData = new byte[readSize];
        _writeData = new byte[writeSize];

        BuildChunks(readBlocks, isWrite: false, _readChunks);
        BuildChunks(writeBlocks, isWrite: true, _writeChunks);
    }

    /// <summary>
    /// Sorts the symbols by IndexGroup and IndexOffset and merges them into contiguous blocks.
    /// A block never spans more than one IndexGroup.
    /// Blocks are packed one after another in the data buffer.
    /// </summary>
    private static List<Block> BuildBlocks(List<IAdsSymbol> symbols, int maxGap, List<SymbolSlice> slices, out int dataSize)
    {
        var blocks = new List<Block>();
        dataSize = 0;
        if (symbols.Count == 0) return blocks;

        symbols.Sort((a, b) => a.IndexGroup != b.IndexGroup
            ? a.IndexGroup.CompareTo(b.IndexGroup)
            : a.IndexOffset.CompareTo(b.IndexOffset));

        var indexGroup = symbols[0].IndexGroup;
        var blockStart = symbols[0].IndexOffset;
        var blockEnd = blockStart;

        foreach (var symbol in symbols)
        {
            var start = symbol.IndexOffset;
            var end = start + (uint)symbol.ByteSize;

            // Other IndexGroup or gap too large: close the current block and start a new one
            if (symbol.IndexGroup != indexGroup || start > blockEnd + (uint)maxGap)
            {
                blocks.Add(new Block(indexGroup, blockStart, (int)(blockEnd - blockStart), dataSize));
                dataSize += (int)(blockEnd - blockStart);
                indexGroup = symbol.IndexGroup;
                blockStart = start;
                blockEnd = start;
            }

            blockEnd = Math.Max(blockEnd, end);
            slices.Add(new SymbolSlice(symbol, dataSize + (int)(start - blockStart)));
        }

        blocks.Add(new Block(indexGroup, blockStart, (int)(blockEnd - blockStart), dataSize));
        dataSize += (int)(blockEnd - blockStart);
        return blocks;
    }

    /// <summary>
    /// Splits the blocks into chunks of max. <see cref="MAX_SUM_ENTRIES"/> and allocates the request buffers.
    /// </summary>
    private static void BuildChunks(List<Block> blocks, bool isWrite, List<Chunk> chunks)
    {
        foreach (var part in blocks.Chunk(MAX_SUM_ENTRIES))
        {
            var dataOffset = part[0].DataOffset;
            var dataLength = part[^1].DataOffset + part[^1].Length - dataOffset;
            var count = part.Length;
            var request = new byte[count * HEADER_SIZE + (isWrite ? dataLength : 0)];
            var response = new byte[count * RESULT_SIZE + (isWrite ? 0 : dataLength)];

            var span = request.AsSpan();
            foreach (var block in part)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(span, block.IndexGroup);
                BinaryPrimitives.WriteUInt32LittleEndian(span[4..], block.IndexOffset);
                BinaryPrimitives.WriteInt32LittleEndian(span[8..], block.Length);
                span = span[HEADER_SIZE..];
            }

            chunks.Add(new Chunk(part, dataOffset, dataLength, request, response));
        }
    }

    /// <summary>
    /// Each sub-command returns its own ADS error code at the start of the response.
    /// </summary>
    private static void ThrowOnSubCommandError(Chunk chunk)
    {
        for (var i = 0; i < chunk.Blocks.Length; i++)
        {
            var errorCode = (AdsErrorCode)BinaryPrimitives.ReadUInt32LittleEndian(chunk.Response.AsSpan(i * RESULT_SIZE));
            if (errorCode == AdsErrorCode.NoError) continue;
            var block = chunk.Blocks[i];
            throw new AdsErrorException(
                $"Sum command failed for IndexGroup 0x{block.IndexGroup:X}, IndexOffset 0x{block.IndexOffset:X}, Length {block.Length}",
                errorCode);
        }
    }

    /// <summary>
    /// Resets all 'oc_write' symbols to zero, e.g. before disconnecting.
    /// </summary>
    public void WriteNullData()
    {
        if (!CanCommunicate()) return;
        try
        {
            _writeData.AsSpan().Clear();
            Write();
        }
        catch
        {
            // Best effort only, connection may already be gone
        }
    }

    /// <summary>
    /// Contiguous address range in the PLC and its position in the data buffer.
    /// </summary>
    private readonly record struct Block(uint IndexGroup, uint IndexOffset, int Length, int DataOffset);

    /// <summary>
    /// Blocks transferred with one ADS request. Their data is contiguous in the data buffer.
    /// </summary>
    private sealed record Chunk(Block[] Blocks, int DataOffset, int DataLength, byte[] Request, byte[] Response);
}
