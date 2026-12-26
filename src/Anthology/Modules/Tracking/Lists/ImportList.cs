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
            if (input.Length == 0)
                return null;

            return encoding.ToLowerInvariant() switch
            {
                "gzip" or "x-gzip" => DecompressInflate(
                    input,
                    source => new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
                    ct
                ),
                "deflate" => DecompressDeflate(input, ct),
                "br" => DecompressBrotli(input, ct),
                _ => null,
            };
        }

        private static byte[]? DecompressDeflate(byte[] input, CancellationToken ct) =>
            DecompressInflate(
                input,
                source => new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true),
                ct
            )
            ?? DecompressInflate(
                input,
                source => new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true),
                ct
            );

        private static byte[]? DecompressInflate(
            byte[] input,
            Func<Stream, Stream> createDecompressor,
            CancellationToken ct
        )
        {
            try
            {
                using var source = new MemoryStream(input, writable: false);
                using var decompressor = createDecompressor(source);
                var output = ReadLimited(decompressor, MaxResponseBytes, ct);
                if (output is null)
                    return null;
                return IsInflateFinished(decompressor) ? output : null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return null;
            }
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
