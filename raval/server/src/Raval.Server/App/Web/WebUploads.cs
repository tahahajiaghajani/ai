using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.App.Web;

/// <summary>
/// Request bodies larger than the host takes (Vercel refuses one over 4.5 MB before the server sees it): the browser sends
/// the body in parts (<c>PUT /api/uploads/{id}/{n}</c>) and then the request itself without one, naming the parts
/// (<see cref="Header"/>); this puts the body together, so the endpoint reads it as if it had come whole. The parts are the
/// uploader's alone, count toward one person's limit while they wait, and go when they were used or given up
/// (<see cref="Waits"/>).
/// </summary>
public sealed class WebUploads(Db db, SettingsService settings)
{
    public const string Header = "X-Raval-Upload", TypeHeader = "X-Raval-Upload-Type";
    /// <summary>The largest part, under the host's limit; the browser cuts at 4 MB (web: <c>app/uploads.ts</c>).</summary>
    public const int MaxPart = 4_400_000;
    private const int MaxParts = 100;
    /// <summary>An upload (of part p) that got no part for ten minutes is given up: it counts no more, and the next round of
    /// <see cref="Prune"/> throws it away. Judged by the upload, not by the part: a slow one keeps its first parts.</summary>
    private const string Waits = "exists (select 1 from core.upload_parts l where l.upload_id = p.upload_id and l.created_at > now() - interval '10 minutes')";

    public async Task Put(Guid user, Guid upload, int n, Stream body, CancellationToken ct)
    {
        if (n is < 0 or >= MaxParts) throw ApiException.BadRequest("شمارهٔ این بخش از فایل درست نیست.");
        using var part = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (part.Length + read > MaxPart) throw ApiException.BadRequest("این بخش از فایل بزرگ‌تر از اندازهٔ مجاز است.", "too_large");
            part.Write(buffer, 0, read);
        }
        // one upload holds a file of the largest size and what surrounds it in the form; two of them may wait per person (one
        // given up half-way beside the one sent again), the browser sends its others after them
        var megabytes = (await settings.Get<StorageSettings>(ct)).MaxUploadMb;
        var most = (megabytes + 2L) * 1024 * 1024;
        var (mine, all) = await db.One<(long, long)>($"""
            select coalesce(sum(length(data)) filter (where upload_id = @upload), 0)::bigint, coalesce(sum(length(data)), 0)::bigint
            from core.upload_parts p where user_id = @user and not (upload_id = @upload and n = @n) and (upload_id = @upload or {Waits})
            """, new { user, upload, n }, ct);
        if (mine + part.Length > most)
            throw ApiException.BadRequest($"حجم فایل بیش از {PersianText.ToPersianDigits(megabytes.ToString(System.Globalization.CultureInfo.InvariantCulture))} مگابایت است.", "too_large");
        if (all + part.Length > 2 * most)
            throw new ApiException(StatusCodes.Status429TooManyRequests, "upload_busy", "بارگذاری‌های دیگر شما هنوز تمام نشده‌اند؛ چند دقیقهٔ دیگر دوباره امتحان کنید.");
        var kept = await db.Exec("""
            insert into core.upload_parts (upload_id, n, user_id, data) values (@upload, @n, @user, @data)
            on conflict (upload_id, n) do update set data = excluded.data, created_at = now() where core.upload_parts.user_id = excluded.user_id
            """, new { upload, n, user, data = part.ToArray() }, ct);
        if (kept == 0) throw ApiException.Forbidden("این بارگذاری از آنِ شما نیست.");
    }

    /// <summary>A request that names an upload gets its parts as its body.</summary>
    internal async Task Middleware(HttpContext ctx, RequestDelegate next)
    {
        if (!ctx.Request.Headers.TryGetValue(Header, out var named)) { await next(ctx); return; }
        // the scoped UserContext of this request, as the authentication filled it
        if (ctx.RequestServices.GetRequiredService<UserContext>().User is not { } user) throw ApiException.Unauthorized();
        var (id, count) = Named(named.ToString());
        var sizes = (await db.Query<(int N, long Size)>(
            "select n, length(data)::bigint from core.upload_parts where upload_id = @id and user_id = @user order by n", new { id, user = user.Id }, ctx.RequestAborted)).ToList();
        if (sizes.Count != count || sizes.Where((s, i) => s.N != i).Any())
            throw ApiException.BadRequest("فایل کامل نرسید؛ دوباره بارگذاری کنید.", "upload_incomplete");
        ctx.Request.Body = new Parts(db, id, count);
        ctx.Request.ContentLength = sizes.Sum(s => s.Size);
        ctx.Request.ContentType = ctx.Request.Headers[TypeHeader].ToString();
        try { await next(ctx); }
        finally { await db.Exec("delete from core.upload_parts where upload_id = @id and user_id = @user", new { id, user = user.Id }); }
    }

    private static (Guid, int) Named(string header)
    {
        var at = header.IndexOf('/');
        return at > 0 && Guid.TryParse(header.AsSpan(0, at), out var id) && int.TryParse(header.AsSpan(at + 1), out var count) && count is > 0 and <= MaxParts
            ? (id, count) : throw ApiException.BadRequest("نشانی بارگذاری درست نیست.");
    }

    internal Task Prune(CancellationToken ct) => db.Exec($"delete from core.upload_parts p where not {Waits}", ct: ct);

    /// <summary>The parts of an upload one after another, each read from the database when the one before it was used up.</summary>
    private sealed class Parts(Db db, Guid upload, int count) : Stream
    {
        private byte[] _part = [];
        private int _at, _next;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0) return 0;
            while (_at == _part.Length)
            {
                if (_next == count) return 0;
                _part = await db.Scalar<byte[]>("select data from core.upload_parts where upload_id = @upload and n = @n", new { upload, n = _next }, ct)
                    ?? throw ApiException.BadRequest("فایل کامل نرسید؛ دوباره بارگذاری کنید.", "upload_incomplete");
                (_at, _next) = (0, _next + 1);
            }
            var n = Math.Min(buffer.Length, _part.Length - _at);
            _part.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count1, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count1), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count1) => throw new NotSupportedException("read it asynchronously");
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count1) => throw new NotSupportedException();
    }
}
