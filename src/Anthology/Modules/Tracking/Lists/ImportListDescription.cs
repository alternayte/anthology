using System.Net;
using System.Net.Sockets;
using System.Text;
using Anthology.Kernel;
using Deedbox;
using FluentValidation;

namespace Anthology.Modules.Tracking;

public static class ImportListDescription
{
    public const string HttpClientName = "ListDescriptionImport";

    private const int MaxDescriptionLength = 1000;
    private const int MaxResponseBytes = 64 * 1024;
    private const int MaxRedirects = 5;

    public sealed record Command(
        string? Url,
        Guid UserId,
        Guid ListId,
        DateTimeOffset At,
        string? Description = null
    ) : ICommand<Result<CuratedListDto>>, ICuratedListCommand;

    public sealed class Validator : AbstractValidator<Command>
    {
        public Validator()
        {
            RuleFor(x => x.Url).NotEmpty();
        }
    }

    public sealed class Handler(
        IEventStore store,
        IHttpClientFactory httpClientFactory,
        TrackingDbContext db,
        IDnsResolver dnsResolver
    ) : ICommandHandler<Command, Result<CuratedListDto>>
    {
        static Handler()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public async Task<Result<CuratedListDto>> Handle(Command command, CancellationToken ct)
        {
            var list = await db
                .Lists.AsNoTracking()
                .FirstOrDefaultAsync(l => l.ListId == command.ListId, ct);

            if (list is null || list.UserId != command.UserId)
                return Error.NotFound("lists.not_found", "List not found.");

            if (list.IsDeleted)
                return Error.Conflict("lists.deleted", "List has been deleted.");

            if (
                !Uri.TryCreate(command.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            )
                return Unreadable();

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (client.Timeout != Timeout.InfiniteTimeSpan)
                timeoutCts.CancelAfter(client.Timeout);
            var token = timeoutCts.Token;

            string? text = null;
            try
            {
                var currentUri = uri;
                for (var hop = 0; hop <= MaxRedirects; hop++)
                {
                    if (
                        !await ResolvesToPublicAddressesAsync(
                            currentUri.DnsSafeHost,
                            token,
                            dnsResolver
                        )
                    )
                        return Unreadable();

                    using var response = await client.GetAsync(
                        currentUri,
                        HttpCompletionOption.ResponseHeadersRead,
                        token
                    );

                    if (IsRedirect(response.StatusCode))
                    {
                        if (
                            hop == MaxRedirects
                            || response.Headers.Location is null
                            || !Uri.TryCreate(
                                currentUri,
                                response.Headers.Location,
                                out var nextUri
                            )
                        )
                            return Unreadable();

                        if (
                            nextUri.Scheme != Uri.UriSchemeHttp
                            && nextUri.Scheme != Uri.UriSchemeHttps
                        )
                            return Unreadable();

                        currentUri = nextUri;
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                        return Unreadable();

                    if (response.Content.Headers.ContentLength > MaxResponseBytes)
                        return DescriptionTooLong();

                    var read = await ReadBoundedStringAsync(response.Content, token);
                    if (read is null)
                        return DescriptionTooLong();

                    text = read;
                    break;
                }
            }
            catch (HttpRequestException)
            {
                return Unreadable();
            }
            catch (IOException)
            {
                return Unreadable();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Unreadable();
            }
            catch (InvalidOperationException)
            {
                return Unreadable();
            }

            if (text is null || text.Contains('\0'))
                return Unreadable();

            var description = text.Trim();
            if (description.Length > MaxDescriptionLength)
                return DescriptionTooLong();

            return await CuratedList.Execute(store, command with { Description = description }, ct);
        }

        internal static async Task<bool> ResolvesToPublicAddressesAsync(
            string host,
            CancellationToken ct,
            IDnsResolver? dnsResolver = null
        )
        {
            if (IPAddress.TryParse(host, out var literal))
                return IsPublicAddress(literal);

            IPAddress[] addresses;
            try
            {
                addresses = await (dnsResolver ?? new SystemDnsResolver()).ResolveAsync(host, ct);
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }

            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }

        internal static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return false;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return b[0] != 0
                    && b[0] != 10
                    && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                    && !(b[0] == 169 && b[1] == 254)
                    && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    && !(b[0] == 192 && b[1] == 168)
                    && !(b[0] == 192 && b[1] == 0 && b[2] == 0)
                    && !(b[0] == 192 && b[1] == 0 && b[2] == 2)
                    && !(b[0] == 192 && b[1] == 88 && b[2] == 99)
                    && !(b[0] == 198 && (b[1] == 18 || b[1] == 19))
                    && !(b[0] == 198 && b[1] == 51 && b[2] == 100)
                    && !(b[0] == 203 && b[1] == 0 && b[2] == 113)
                    && b[0] < 224;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Any))
                    return false;
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                    return false;

                var b = address.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC)
                    return false;
                if (b.Take(12).All(x => x == 0))
                    return IsPublicAddress(new IPAddress(b[12..]));
                if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
                {
                    if (b[4..12].All(x => x == 0))
                        return IsPublicAddress(new IPAddress(b[12..]));
                    return false;
                }
                if (
                    b.Take(8).All(x => x == 0)
                    && b[8] == 0xFF
                    && b[9] == 0xFF
                    && b[10] == 0x00
                    && b[11] == 0x00
                )
                    return IsPublicAddress(new IPAddress(b[12..]));
                if (b[0] == 0x20 && b[1] == 0x02)
                    return IsPublicAddress(new IPAddress(b[2..6]));
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
                    return false;
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                    return false;
                if (b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0x00)
                    return false;
                if (
                    b[0] == 0x20
                    && b[1] == 0x01
                    && b[2] == 0x00
                    && b[3] == 0x02
                    && b[4] == 0x00
                    && b[5] == 0x00
                )
                    return false;
                if (
                    b[0] == 0x20
                    && b[1] == 0x01
                    && b[2] == 0x00
                    && ((b[3] & 0xf0) == 0x10 || (b[3] & 0xf0) == 0x20)
                )
                    return false;
                if (
                    b[0] == 0x01
                    && b[1] == 0x00
                    && b[2] == 0x00
                    && b[3] == 0x00
                    && b[4] == 0x00
                    && b[5] == 0x00
                    && b[6] == 0x00
                    && b[7] == 0x00
                )
                    return false;
                return true;
            }

            return false;
        }

        private static async Task<string?> ReadBoundedStringAsync(
            HttpContent content,
            CancellationToken ct
        )
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxResponseBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
                if (read == 0)
                    break;
                total += read;
            }

            if (total > MaxResponseBytes)
                return null;

            var (encoding, offset) = ResolveEncoding(
                buffer,
                total,
                content.Headers.ContentType?.CharSet
            );
            var text = encoding.GetString(buffer, offset, total - offset);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }

        private static (Encoding Encoding, int Offset) ResolveEncoding(
            byte[] buffer,
            int length,
            string? charset
        )
        {
            if (
                length >= 4
                && buffer[0] == 0xFF
                && buffer[1] == 0xFE
                && buffer[2] == 0x00
                && buffer[3] == 0x00
            )
                return (new UTF32Encoding(bigEndian: false, byteOrderMark: true), 4);

            if (
                length >= 4
                && buffer[0] == 0x00
                && buffer[1] == 0x00
                && buffer[2] == 0xFE
                && buffer[3] == 0xFF
            )
                return (new UTF32Encoding(bigEndian: true, byteOrderMark: true), 4);

            if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                return (Encoding.UTF8, 3);

            if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
                return (Encoding.Unicode, 2);

            if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
                return (Encoding.BigEndianUnicode, 2);

            return (ResolveCharsetEncoding(charset), 0);
        }

        private static Encoding ResolveCharsetEncoding(string? charset)
        {
            if (string.IsNullOrWhiteSpace(charset))
                return Encoding.UTF8;

            try
            {
                return Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.UTF8;
            }
        }

        private static bool IsRedirect(HttpStatusCode statusCode) =>
            statusCode
                is HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect;

        private static Error Unreadable() =>
            Error.Unprocessable(
                "lists.description_unreadable",
                "Could not read the text at the url."
            );

        private static Error DescriptionTooLong() =>
            Error.Validation(
                "lists.description_too_long",
                "Description must be 1000 characters or fewer."
            );
    }
}
