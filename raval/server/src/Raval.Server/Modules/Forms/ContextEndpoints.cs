using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Modules;

namespace Raval.Modules.Forms;

/// <summary>
/// <c>GET /api/forms/context</c> — what form expressions read of the signed-in person and the day (<see cref="ExprContext"/>:
/// <c>$me</c>, <c>$myUnit</c>, <c>$myRoles</c>, <c>$today</c>). The browser previews defaults, conditions, calculations
/// and rules with it (web/src/components/forms/context.ts); the server decides with the same values when it saves. Only the
/// person's own name, title, unit and role codes are in it. Mapped by <see cref="FormsModule"/>.
/// </summary>
public static class ContextEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/forms", "forms");

        g.MapGet("/context", async (UserContext who, Db db, CancellationToken ct) =>
        {
            who.Require();
            return Results.Ok((await db.Use(c => ExprContext.Load(c, null, who, ct), ct)).ToJson());
        });
    }
}
