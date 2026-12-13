using System.Buffers.Binary;
using System.Text;

namespace LadderEditor;

// ESP-IDF NVS v2 format. Provisioning only needs a namespace and UTF-8 strings.
internal sealed class ControllerProvisioningPartition
{
    public const string FlashOffset = "0x2B0000";

    private const int PageSize = 4096;
    private const int PageCount = 6;
    private const int EntrySize = 32;
    private const int EntryTableOffset = 32;
    private const int FirstEntryOffset = 64;
    private const int EntriesPerPage = (PageSize - FirstEntryOffset) / EntrySize;
    private const byte NetworkNamespace = 1;
    private const byte UnsignedByteType = 0x01;
    private const byte StringType = 0x21;

    private readonly byte[] _image = new byte[PageSize * PageCount];
    private int _pageNumber;
    private int _entryNumber;

    public ControllerProvisioningPartition()
    {
        _image.AsSpan().Fill(0xFF);
        OpenPage();

        var entry = ReserveEntries(1);
        WriteHeader(entry, 0, UnsignedByteType, 1, "network");
        entry[24] = NetworkNamespace;
        WriteHeaderChecksum(entry);
    }

    public byte[] Image => _image;

    public void WriteString(string key, string value)
    {
        var dataSize = Encoding.UTF8.GetByteCount(value) + 1;
        var span = 1 + (dataSize + EntrySize - 1) / EntrySize;
        if (span >= EntriesPerPage || value.Contains('\0'))
            throw new InvalidDataException($"The provisioning value for {key} is invalid.");

        var entries = ReserveEntries(span);
        var entry = entries[..EntrySize];
        var data = entries.Slice(EntrySize, dataSize);
        Encoding.UTF8.GetBytes(value, data[..^1]);
        data[^1] = 0;

        WriteHeader(entry, NetworkNamespace, StringType, span, key);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[24..], (ushort)dataSize);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], ~UpdateChecksum(0, data));
        WriteHeaderChecksum(entry);
    }

    private Span<byte> Page => _image.AsSpan(_pageNumber * PageSize, PageSize);

    private void OpenPage()
    {
        var page = Page;
        BinaryPrimitives.WriteUInt32LittleEndian(page, 0xFFFFFFFE); // Active
        BinaryPrimitives.WriteInt32LittleEndian(page[4..], _pageNumber);
        page[8] = 0xFE; // NVS v2
        BinaryPrimitives.WriteUInt32LittleEndian(page[28..], ~UpdateChecksum(0, page[4..28]));
    }

    private Span<byte> ReserveEntries(int count)
    {
        if (_entryNumber + count >= EntriesPerPage)
        {
            if (_pageNumber + 1 >= PageCount - 1)
                throw new InvalidDataException("The controller provisioning partition is full.");
            BinaryPrimitives.WriteUInt32LittleEndian(Page, 0xFFFFFFFC); // Full
            _pageNumber++;
            _entryNumber = 0;
            OpenPage();
        }

        var page = Page;
        var start = _entryNumber;
        var end = start + count;
        for (; _entryNumber < end; _entryNumber++)
        {
            var bit = _entryNumber * 2;
            page[EntryTableOffset + bit / 8] &= unchecked((byte)~(1 << (bit % 8)));
        }
        return page.Slice(FirstEntryOffset + start * EntrySize, count * EntrySize);
    }

    private static void WriteHeader(Span<byte> entry, byte ns, byte type, int span, string key)
    {
        entry[0] = ns;
        entry[1] = type;
        entry[2] = (byte)span;
        var keyField = entry[8..24];
        keyField.Clear();
        Encoding.ASCII.GetBytes(key, keyField[..^1]);
    }

    private static void WriteHeaderChecksum(Span<byte> entry)
    {
        var checksum = UpdateChecksum(0, entry[..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], ~UpdateChecksum(checksum, entry[8..]));
    }

    private static uint UpdateChecksum(uint checksum, ReadOnlySpan<byte> data)
    {
        // Equivalent to zlib.crc32(data, 0xFFFFFFFF) after complementing the final state.
        foreach (var octet in data)
        {
            checksum ^= octet;
            for (var bit = 0; bit < 8; bit++)
                checksum = (checksum & 1) == 0 ? checksum >> 1 : (checksum >> 1) ^ 0xEDB88320u;
        }
        return checksum;
    }
}
