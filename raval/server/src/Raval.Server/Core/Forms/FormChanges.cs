namespace Raval.Core.Forms;

/// <summary>
/// Something that keeps what it read of the published forms (the report catalogue keeps their datasets for half a minute)
/// and forgets it when the forms module publishes, changes or deletes a form on this server — so a form just published is
/// reportable at once, under its new key and with its new fields; another server forgets its copy within its own time limit.
/// The forms module calls it once the change has committed (<c>FormStore</c>).
/// </summary>
public interface IFormChanges
{
    void Changed(Guid formId);
}
