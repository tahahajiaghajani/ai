using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>Files of form records: readable by whoever may read a record that holds the file, unless the file's field
/// is hidden for the person or sensitive without ViewSensitive (the value is masked there too).</summary>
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
        return false;
    }
}
