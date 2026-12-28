using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>A text of <c>readings/*.json</c>: what a person wrote (and asked for after seeing the first result), and the plan a careful
/// person made of it.</summary>
public sealed class ReadingCase
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Instructions { get; set; } = [];
    public ComposerPlan Plan { get; set; } = new();
    /// <summary>What whoever starts enters.</summary>
    public List<PlanField> Start { get; set; } = [];
    /// <summary>Questions the text leaves open («actor:s2»: nobody is named for it).</summary>
    public List<string> Questions { get; set; } = [];
}
