using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using Anthology.Kernel;
using Anthology.Modules.Catalog;
using Deedbox;
using FluentValidation;

namespace Anthology.Modules.Tracking;

public sealed class ImportListOptions
{
    public const string Section = "ImportList";
    public bool AllowPrivateAddresses { get; set; }
}

public sealed record ImportListDto(
    Guid ListId,
    int AddedCount,
    IReadOnlyList<string> UnmatchedLines,
    IReadOnlyList<string> AmbiguousLines
);

public static class ImportList
{
    public const string HttpClientName = "ImportList";

    private const int MaxResponseBytes = 1024 * 1024;
    private const int MaxLines = 1000;
    private const int MaxMatchedTitles = 500;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    static ImportList()
    {
        AppContext.SetSwitch("System.IO.Compression.UseStrictValidation", true);
    }

    public sealed record Command(
        string Name,
        string Url,
        Guid UserId,
        Guid ListId,
        DateTimeOffset At
    ) : ICommand<Result<ImportListDto>>, ICuratedListCommand
    {
        public IReadOnlyList<Guid> MatchedTitleIds { get; init; } = [];
    }

    public sealed class Validator : AbstractValidator<Command>
    {
        public Validator()
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
            RuleFor(x => x.Url)
                .NotEmpty()
                .Must(BeAbsoluteHttpUrl)
                .WithMessage("URL must be an absolute HTTP or HTTPS URL.");
        }

        private static bool BeAbsoluteHttpUrl(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public sealed class Handler(
        IEventStore store,
        CatalogDbContext catalogDb,
        IHttpClientFactory httpClientFactory
    ) : ICommandHandler<Command, Result<ImportListDto>>
    {
        private static readonly uint[] Crc32Table = CreateCrc32Table();

        public async Task<Result<ImportListDto>> Handle(Command command, CancellationToken ct)
        {
            var linesResult = await FetchLinesAsync(command.Url, ct);
            if (linesResult.IsError)
                return linesResult.Error;

            var lines = linesResult.Value;
            var lineNames = await LowerLinesAsync(lines, ct);
            var uniqueLineNames = lineNames.Distinct().ToList();
            var titles = await catalogDb
                .Titles.AsNoTracking()
                .Where(t =>
                    t.ParentTitleId == null
                    && t.MediaType != MediaType.Season
                    && t.MediaType != MediaType.Episode
                    && uniqueLineNames.Contains(t.Name.ToLower())
                )
                .Select(t => new { t.TitleId, LowerName = t.Name.ToLower() })
                .ToListAsync(ct);

            var titleIdsByName = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
            foreach (var title in titles)
            {
                if (!titleIdsByName.TryGetValue(title.LowerName, out var ids))
                {
                    ids = [];
                    titleIdsByName[title.LowerName] = ids;
                }

                if (!ids.Contains(title.TitleId))
                    ids.Add(title.TitleId);
            }

            var titleIds = new List<Guid>();
            var seenTitleIds = new HashSet<Guid>();
            var unmatchedLines = new List<string>();
            var ambiguousLines = new List<string>();

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (!titleIdsByName.TryGetValue(lineNames[i], out var matches))
                {
                    unmatchedLines.Add(line);
                }
                else if (matches.Count > 1)
                {
                    ambiguousLines.Add(line);
                }
                else
                {
                    var titleId = matches[0];
                    if (seenTitleIds.Add(titleId))
                    {
                        titleIds.Add(titleId);
                        if (titleIds.Count > MaxMatchedTitles)
                            return Error.Unprocessable(
                                "lists.import_too_many_matches",
                                "The list file matches too many titles."
                            );
                    }
                }
            }

            var matchedCommand = command with { MatchedTitleIds = titleIds };
            var result = await store
                .WithMetadata(m => TrackingMetadata.For(m, command.UserId))
                .Execute<CuratedListState>(
                    StreamId.From(command.ListId),
                    state => CuratedList.Decide(state, matchedCommand),
                    ct
                );

            return result.Match<Result<ImportListDto>>(
                _ => new ImportListDto(
                    command.ListId,
                    titleIds.Count,
                    unmatchedLines,
                    ambiguousLines
                ),
                error => error
            );
        }

        private sealed record LoweredLine(int Ordinal, string Name);

        private async Task<List<string>> LowerLinesAsync(
            IReadOnlyList<string> lines,
            CancellationToken ct
        )
        {
            if (lines.Count == 0)
                return [];

            var lowered = await catalogDb
                .Database.SqlQueryRaw<LoweredLine>(
                    """
                    SELECT u.ordinal::int AS ordinal, lower(u.value) AS name
                    FROM unnest({0}) WITH ORDINALITY AS u(value, ordinal)
                    ORDER BY u.ordinal
                    """,
                    new object[] { lines.ToArray() }
                )
                .ToListAsync(ct);
            return lowered.Select(l => l.Name).ToList();
        }

        private async Task<Result<IReadOnlyList<string>>> FetchLinesAsync(
            string url,
            CancellationToken ct
        )
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FetchTimeout);
            var token = timeoutCts.Token;

            try
            {
                var client = httpClientFactory.CreateClient(HttpClientName);
                var currentUri = new Uri(url, UriKind.Absolute);

                for (var redirects = 0; redirects <= MaxRedirects; redirects++)
                {
                    using var response = await client.GetAsync(
                        currentUri,
                        HttpCompletionOption.ResponseHeadersRead,
                        token
                    );

                    if (
                        IsRedirect(response.StatusCode) && response.Headers.Location is { } location
                    )
                    {
                        if (redirects == MaxRedirects)
                            return FetchFailed();

                        Uri nextUri;
                        if (location.IsAbsoluteUri)
                        {
                            nextUri = location;
                        }
                        else if (!Uri.TryCreate(currentUri, location, out var resolvedUri))
                        {
                            return FetchFailed();
                        }
                        else
                        {
                            nextUri = resolvedUri;
                        }

                        if (!IsHttpUrl(nextUri))
                            return FetchFailed();

                        currentUri = nextUri;
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                        return FetchFailed();

                    if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                        return FetchFailed();

                    var content = await ReadLimitedContentAsync(response.Content, token);
                    if (content is null)
                        return FetchFailed();

                    var lines = new List<string>();
                    using var reader = new StringReader(content);
                    while (reader.ReadLine() is { } line)
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0)
                            continue;
                        if (lines.Count >= MaxLines)
                            return Error.Unprocessable(
                                "lists.import_too_many_lines",
                                "The list file has too many lines."
                            );
                        lines.Add(trimmed);
                    }

                    return Result<IReadOnlyList<string>>.FromValue(lines);
                }

                return FetchFailed();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return FetchFailed();
            }
            catch (HttpRequestException)
            {
                return FetchFailed();
            }
            catch (IOException)
            {
                return FetchFailed();
            }
            catch (InvalidDataException)
            {
                return FetchFailed();
            }
            catch (InvalidOperationException)
            {
                return FetchFailed();
            }
            catch (System.Net.Sockets.SocketException)
            {
                return FetchFailed();
            }
        }

        private static async Task<string?> ReadLimitedContentAsync(
            HttpContent content,
            CancellationToken ct
        )
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            var data = await ReadLimitedAsync(stream, MaxResponseBytes, ct);
            if (data is null)
                return null;

            var encodings = content
                .Headers.ContentEncoding.SelectMany(value =>
                    value.Split(
                        ',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                    )
                )
                .Where(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                .ToList();

            for (var i = encodings.Count - 1; i >= 0; i--)
            {
                data = Decompress(data, encodings[i], ct);
                if (data is null)
                    return null;
            }

            using var buffer = new MemoryStream(data, writable: false);
            using var reader = new StreamReader(
                buffer,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true
            );
            return await reader.ReadToEndAsync(ct);
        }

        private static async Task<byte[]?> ReadLimitedAsync(
            Stream stream,
            int limit,
            CancellationToken ct
        )
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > limit)
                    return null;

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        private static byte[]? ReadLimited(Stream stream, int limit, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (buffer.Length + read > limit)
                    return null;

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        private static byte[]? Decompress(byte[] input, string encoding, CancellationToken ct)
        {
            var normalized = encoding.ToLowerInvariant();
            if (normalized is not ("gzip" or "x-gzip" or "deflate" or "br"))
                return null;
            if (input.Length == 0)
                return null;

            return normalized switch
            {
                "gzip" or "x-gzip" => DecompressGzip(input, ct),
                "deflate" => DecompressDeflate(input, ct),
                "br" => DecompressBrotli(input, ct),
                _ => null,
            };
        }

        private static byte[]? DecompressDeflate(byte[] input, CancellationToken ct) =>
            HasZLibHeader(input)
                ? DecompressInflate(
                    input,
                    source => new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true),
                    ct
                )
                : DecompressInflate(
                    input,
                    source => new DeflateStream(
                        source,
                        CompressionMode.Decompress,
                        leaveOpen: true
                    ),
                    ct
                );

        private static bool HasZLibHeader(ReadOnlySpan<byte> input)
        {
            if (input.Length < 2)
                return false;

            var cmf = input[0];
            var flg = input[1];
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && (((cmf << 8) | flg) % 31) == 0;
        }

        private static byte[]? DecompressInflate(
            byte[] input,
            Func<Stream, Stream> createDecompressor,
            CancellationToken ct
        )
        {
            try
            {
                using var source = new OneByteReadStream(input, 0);
                using var decompressor = createDecompressor(source);
                var output = ReadLimited(decompressor, MaxResponseBytes, ct);
                if (output is null)
                    return null;
                return IsInflateFinished(decompressor) && source.Consumed == input.Length
                    ? output
                    : null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return null;
            }
        }

        private static byte[]? DecompressGzip(byte[] input, CancellationToken ct)
        {
            try
            {
                using var output = new MemoryStream();
                var offset = 0;
                while (offset < input.Length)
                {
                    var memberStart = offset;
                    if (input.Length - offset < 10)
                        return null;
                    if (input[offset] != 0x1F || input[offset + 1] != 0x8B)
                        return null;
                    if (input[offset + 2] != 8)
                        return null;

                    var flags = input[offset + 3];
                    if ((flags & 0xE0) != 0)
                        return null;
                    offset += 10;

                    if ((flags & 0x04) != 0)
                    {
                        if (input.Length - offset < 2)
                            return null;
                        var extraLength = input[offset] | (input[offset + 1] << 8);
                        offset += 2;
                        if (input.Length - offset < extraLength)
                            return null;
                        offset += extraLength;
                    }

                    if ((flags & 0x08) != 0 && !SkipZeroTerminated(input, ref offset))
                        return null;
                    if ((flags & 0x10) != 0 && !SkipZeroTerminated(input, ref offset))
                        return null;

                    if ((flags & 0x02) != 0)
                    {
                        if (input.Length - offset < 2)
                            return null;
                        var headerCrc = (ushort)Crc32(
                            input.AsSpan(memberStart, offset - memberStart)
                        );
                        var expectedHeaderCrc = (ushort)(input[offset] | (input[offset + 1] << 8));
                        if (headerCrc != expectedHeaderCrc)
                            return null;
                        offset += 2;
                    }

                    var deflateStart = offset;
                    byte[] memberOutput;
                    int consumed;
                    using (var source = new OneByteReadStream(input, deflateStart))
                    using (
                        var decompressor = new DeflateStream(
                            source,
                            CompressionMode.Decompress,
                            leaveOpen: true
                        )
                    )
                    {
                        using var memberBuffer = new MemoryStream();
                        var chunk = new byte[8192];
                        int read;
                        while ((read = decompressor.Read(chunk, 0, chunk.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (output.Length + memberBuffer.Length + read > MaxResponseBytes)
                                return null;
                            memberBuffer.Write(chunk, 0, read);
                        }

                        if (!IsInflateFinished(decompressor))
                            return null;
                        consumed = source.Consumed;
                        memberOutput = memberBuffer.ToArray();
                    }

                    offset = deflateStart + consumed;
                    if (input.Length - offset < 8)
                        return null;

                    var expectedCrc = ReadUInt32LittleEndian(input, offset);
                    var expectedSize = ReadUInt32LittleEndian(input, offset + 4);
                    if (Crc32(memberOutput) != expectedCrc)
                        return null;
                    if ((uint)memberOutput.Length != expectedSize)
                        return null;
                    output.Write(memberOutput, 0, memberOutput.Length);
                    offset += 8;
                }

                return output.ToArray();
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return null;
            }
        }

        private static bool SkipZeroTerminated(byte[] input, ref int offset)
        {
            while (offset < input.Length)
            {
                if (input[offset++] == 0)
                    return true;
            }

            return false;
        }

        private static uint ReadUInt32LittleEndian(byte[] input, int offset) =>
            input[offset]
            | ((uint)input[offset + 1] << 8)
            | ((uint)input[offset + 2] << 16)
            | ((uint)input[offset + 3] << 24);

        private static uint Crc32(ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var value in data)
                crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        private static uint[] CreateCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                var value = i;
                for (var bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                table[i] = value;
            }

            return table;
        }

        // The .NET inflate streams accept truncated input at EOF unless strict validation is on
        // before their type initializes, so check the inflater reached the end of the stream.
        private static bool IsInflateFinished(Stream decompressor)
        {
            var deflateField = decompressor
                .GetType()
                .GetField("_deflateStream", BindingFlags.Instance | BindingFlags.NonPublic);
            var target = deflateField?.GetValue(decompressor) ?? decompressor;
            var inflater = target
                .GetType()
                .GetField("_inflater", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(target);
            var finished = inflater
                ?.GetType()
                .GetMethod(
                    "Finished",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                )
                ?.Invoke(inflater, null);
            return finished is true;
        }

        private static byte[]? DecompressBrotli(byte[] input, CancellationToken ct)
        {
            try
            {
                using var decoder = new BrotliDecoder();
                using var output = new MemoryStream();
                var chunk = new byte[8192];
                var offset = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var status = decoder.Decompress(
                        input.AsSpan(offset),
                        chunk,
                        out var consumed,
                        out var written
                    );
                    offset += consumed;
                    if (written > 0)
                    {
                        if (output.Length + written > MaxResponseBytes)
                            return null;
                        output.Write(chunk, 0, written);
                    }

                    if (status == OperationStatus.Done)
                        return offset == input.Length ? output.ToArray() : null;
                    if (status != OperationStatus.DestinationTooSmall)
                        return null;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return null;
            }
        }

        private sealed class OneByteReadStream : Stream
        {
            private readonly byte[] data;
            private readonly int offset;
            private int position;

            public OneByteReadStream(byte[] data, int offset)
            {
                this.data = data;
                this.offset = offset;
                position = offset;
            }

            public int Consumed => position - offset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => data.Length - offset;

            public override long Position
            {
                get => position - offset;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int bufferOffset, int count)
            {
                if (count <= 0 || position >= data.Length)
                    return 0;

                buffer[bufferOffset] = data[position++];
                return 1;
            }

            public override int Read(Span<byte> buffer)
            {
                if (buffer.Length == 0 || position >= data.Length)
                    return 0;

                buffer[0] = data[position++];
                return 1;
            }

            public override int ReadByte() => position < data.Length ? data[position++] : -1;

            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int bufferOffset, int count) =>
                throw new NotSupportedException();
        }

        private static bool IsRedirect(HttpStatusCode statusCode) =>
            statusCode
                is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect;

        private static bool IsHttpUrl(Uri uri) =>
            uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

        private static Error FetchFailed() =>
            Error.Unprocessable("lists.import_fetch_failed", "Could not fetch the list file.");
    }

    internal static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 0
                || bytes[0] == 10
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0)
                || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2)
                || (bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
                || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
                || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
                || bytes[0] >= 224;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
                return true;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return true;

            var bytes = address.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC)
                return true;
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
                return true;
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
                return true;
            if (
                bytes[0] == 0
                && bytes[1] == 0
                && bytes[2] == 0
                && bytes[3] == 0
                && bytes[4] == 0
                && bytes[5] == 0
                && bytes[6] == 0
                && bytes[7] == 0
                && bytes[8] == 0
                && bytes[9] == 0
                && bytes[10] == 0
                && bytes[11] == 0
            )
                return true;
            if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B)
                return true;
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
                return true;
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                return true;
            if (
                bytes[0] == 0x20
                && bytes[1] == 0x01
                && bytes[2] == 0x00
                && bytes[3] == 0x02
                && bytes[4] == 0x00
                && bytes[5] == 0x00
            )
                return true;
            if (
                bytes[0] == 0x20
                && bytes[1] == 0x01
                && bytes[2] == 0x00
                && ((bytes[3] & 0xF0) == 0x10 || (bytes[3] & 0xF0) == 0x20)
            )
                return true;
            if (bytes[0] == 0x3F && bytes[1] == 0xFF && (bytes[2] & 0xF0) == 0x00)
                return true;
            if (
                bytes[0] == 0x01
                && bytes[1] == 0x00
                && bytes[2] == 0x00
                && bytes[3] == 0x00
                && bytes[4] == 0x00
                && bytes[5] == 0x00
                && bytes[6] == 0x00
                && bytes[7] == 0x00
            )
                return true;
            if (
                bytes[0] == 0
                && bytes[1] == 0
                && bytes[2] == 0
                && bytes[3] == 0
                && bytes[4] == 0
                && bytes[5] == 0
                && bytes[6] == 0
                && bytes[7] == 0
                && bytes[8] == 0xFF
                && bytes[9] == 0xFF
                && bytes[10] == 0x00
                && bytes[11] == 0x00
            )
                return true;
        }

        return false;
    }
}
