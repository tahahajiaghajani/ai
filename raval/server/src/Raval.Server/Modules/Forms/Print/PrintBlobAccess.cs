using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Storage;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Print;

/// <summary>The files of records' prints: readable by whoever may read the record, print it («خروجی و چاپ» or owning it),
/// read the version it shows (an earlier one only with the record's history: <see cref="RecordPrints.VersionReadable"/>) and
/// see everything the file shows (<see cref="RecordPrints.Downloadable"/>: no field hidden for them, a sensitive value unmasked
/// only with «دیدن داده‌های حساس»). The person who printed it may read it for a day as its uploader.</summary>
public sealed class PrintBlobAccess(Db db, FormStore forms, RecordSecurity security) : IBlobAccess
{
    private sealed class PrintOf
    {
        public Guid RecordId { get; set; }
        public Guid FormId { get; set; }
        public int FormVersion { get; set; }
        /// <summary>The version of the record the print shows.</summary>
        public int PrintVersion { get; set; }
        /// <summary>The record's version now.</summary>
        public int RecordVersion { get; set; }
        public string[] Shown { get; set; } = [];
        public string[] Masked { get; set; } = [];
        public Guid? OwnerId { get; set; }
        public Guid? SecurableId { get; set; }
    }

    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct)
    {
        var prints = await db.Query<PrintOf>("""
            select p.record_id, p.form_id, p.form_version, p.record_version as print_version, r.version as record_version, p.shown, p.masked,
                   r.owner_id, r.securable_id
            from forms.record_prints p join forms.records r on r.id = p.record_id
            where p.blob_id = @blobId and r.deleted_at is null
            limit 5
            """, new { blobId }, ct);
        foreach (var p in prints)
        {
            var form = await forms.Get(p.FormId, ct);
            if (form is null) continue;
            var current = (await forms.Current(form, ct)).Parsed;
            if (!await security.Can(who, form, current, p.RecordId, Perm.ViewItems, ct: ct)) continue;
            var perms = await security.RecordPerms(who, form, p.SecurableId, ct);
            if (!RecordPrints.CanPrint(who, p.OwnerId, perms)) continue;
            if (!RecordPrints.VersionReadable(who, p.OwnerId, perms, p.PrintVersion, p.RecordVersion)) continue;
            var schema = (await forms.Version(p.FormId, p.FormVersion, ct))?.Parsed ?? current;
            var states = await security.FieldAccess(who, schema, current, ct);
            if (RecordPrints.Downloadable(who, perms, p.Shown, p.Masked, schema, current, states)) return true;
        }
        return false;
    }
}
