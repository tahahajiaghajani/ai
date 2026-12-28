using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>Files of form records: readable by whoever may read a record that holds the file, unless the file's field
/// is hidden for the person or sensitive without ViewSensitive (the value is masked there too). A file attached to a
/// record (forms.record_attachments) is read by the record's readers while it stays attached; one of a comment while the
/// comment stands, and of an internal comment only through the record's permissions (RecordSecurity.CanReadInternal).
/// Records in the recycle bin serve none.</summary>
public sealed class FormBlobAccess(Db db, FormStore forms, RecordSecurity security) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct)
    {
        var refs = await db.Query<(Guid RecordId, Guid FormId, int FormVersion, string FieldKey, Guid? SecurableId)>("""
            select rf.record_id, r.form_id, r.form_version, rf.field_key, r.securable_id
            from forms.record_files rf join forms.records r on r.id = rf.record_id
            where rf.blob_id = @blobId and r.deleted_at is null
            limit 20
            """, new { blobId }, ct);
        foreach (var (recordId, formId, formVersion, fieldKey, securableId) in refs)
        {
            var form = await forms.Get(formId, ct);
            if (form is null) continue;
            var current = (await forms.Current(form, ct)).Parsed;
            if (!await security.Can(who, form, current, recordId, Perm.ViewItems, ct: ct)) continue;
            var schema = (await forms.Version(formId, formVersion, ct))?.Parsed ?? current;
            var parts = fieldKey.Split('.', 2);
            var field = schema.Field(parts[0]) ?? current.Field(parts[0]);
            var column = parts.Length > 1 ? field?.Components?.FirstOrDefault(c => c.Key == parts[1]) : null;
            if ((await security.FieldAccess(who, schema, current, ct)).GetValueOrDefault(parts[0]) == "hidden") continue;
            if (field?.Sensitive == true || column?.Sensitive == true || current.Field(parts[0])?.Sensitive == true)
            {
                var perms = await security.RecordPerms(who, form, securableId, ct);
                if (!who.IsSystem && !perms.Has(Perm.ViewSensitive)) continue;
            }
            return true;
        }

        var attached = await db.Query<(Guid RecordId, Guid FormId, bool Internal)>("""
            select a.record_id, r.form_id, coalesce(c.visibility = 'internal', false)
            from forms.record_attachments a
            join forms.records r on r.id = a.record_id
            left join forms.record_comments c on c.id = a.comment_id
            where a.blob_id = @blobId and a.removed_at is null and r.deleted_at is null and (a.comment_id is null or c.deleted_at is null)
            limit 20
            """, new { blobId }, ct);
        foreach (var (recordId, formId, @internal) in attached)
        {
            var form = await forms.Get(formId, ct);
            if (form is null) continue;
            var current = (await forms.Current(form, ct)).Parsed;
            if (!await security.Can(who, form, current, recordId, Perm.ViewItems, ct: ct)) continue;
            if (@internal && !await security.CanReadInternal(who, form, current, recordId, ct: ct)) continue;
            return true;
        }
        return false;
    }
}
