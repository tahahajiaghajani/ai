using System.Runtime.CompilerServices;
using Raval.Core.Data;

namespace Raval.Tests.Infrastructure;

/// <summary>The tests refuse a second pooled connection inside a transaction in every build configuration (CI runs them
/// in Release, where the server itself only logs it): a hold-and-wait on the pool that new code brings fails a test.</summary>
internal static class StrictNesting
{
    [ModuleInitializer]
    internal static void Enable() => Db.StrictNesting = true;
}
