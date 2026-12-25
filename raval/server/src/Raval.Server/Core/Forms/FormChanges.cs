namespace Raval.Core.Forms;

/// <summary>
/// Something that keeps what it read of the published forms (the report catalogue keeps their datasets for half a minute)
/// and forgets it when the forms module publishes, changes or deletes a form on this server — so a form just published is
/// reportable at once, under its new key and with its new fields. The forms module calls it once the change has committed
/// (<c>FormStore</c>). Every other server on the same database is told by the database's announcement of the change
/// (migration 0192, <c>SessionListener</c>), as this one is again a moment later.
/// </summary>
public interface IFormChanges
{
    /// <param name="formId">the form changed; <see cref="Guid.Empty"/> when which forms changed is not known (announcements
    /// were missed while nothing listened)</param>
    void Changed(Guid formId);
}
