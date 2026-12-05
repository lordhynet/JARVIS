using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0055 slice 3: each data-model rule flags its broken example and passes its fixed one. Pure; nothing guessed, nothing executed.
public sealed class DataModelLabTests
{
    private static ModelAttribute Pk(string n) => new(n, "primary");
    private static ModelAttribute Fk(string n, string to) => new(n, "foreign", to);
    private static ModelAttribute A(string n) => new(n);

    private static readonly ModelEntity Customer = new("Customer", [Pk("id"), A("name")]);
    private static readonly ModelEntity Order = new("Order", [Pk("id"), Fk("customer_id", "Customer"), A("placed_at")]);

    private static string[] Rules(DataModel m) => DataModelLab.Check(m).Findings.Select(f => f.Rule).ToArray();

    [Fact]
    public void A_sound_model_has_no_findings_but_says_it_cant_check_beyond_1nf_without_dependencies()
    {
        var report = DataModelLab.Check(new([Customer, Order], [new("Customer", "Order", "one", "many")]));
        Assert.Empty(report.Findings);
        Assert.Equal(DataModelLab.NoDependencies, report.Notice);
        Assert.Equal("data-model-v1", report.Version);
    }

    [Fact]
    public void Missing_primary_and_dangling_foreign_keys_are_found()
    {
        Assert.Equal(["primary-key"], Rules(new([new("Log", [A("line")])], [])));
        Assert.Equal(["foreign-key"], Rules(new([new("Order", [Pk("id"), Fk("customer_id", "Customer")])], [])));
        Assert.Contains("foreign-key", Rules(new([new("Customer", [A("name")]), Order], [])));   // target without a key
    }

    [Fact]
    public void Cardinality_must_be_given_and_many_to_many_needs_a_junction()
    {
        var student = new ModelEntity("Student", [Pk("id")]); var course = new ModelEntity("Course", [Pk("id")]);
        var enrolment = new ModelEntity("Enrolment", [Pk("id"), Fk("student_id", "Student"), Fk("course_id", "Course")]);
        Assert.Equal(["cardinality"], Rules(new([student, course], [new("Student", "Course", null, "many")])));
        Assert.Equal(["many-to-many"], Rules(new([student, course], [new("Student", "Course", "many", "many")])));
        Assert.Empty(Rules(new([student, course, enrolment], [new("Student", "Course", "many", "many", Via: "Enrolment")])));
        Assert.Equal(["relationship"], Rules(new([student], [new("Student", "Ghost", "one", "many")])));
    }

    [Fact]
    public void Numbered_copies_of_one_attribute_break_first_normal_form()
    {
        var contact = new ModelEntity("Contact", [Pk("id"), A("phone1"), A("phone2"), A("phone_3"), A("address")]);
        var finding = Assert.Single(DataModelLab.Check(new([contact], [])).Findings);
        Assert.Equal(("1nf-repeating-group", "Contact"), (finding.Rule, finding.Entity));
        Assert.Contains("phone1", finding.Detail);
        Assert.Empty(Rules(new([new("Point", [Pk("id"), A("x1")])], [])));             // a single numbered name isn't a group
    }

    [Fact]
    public void Declared_dependencies_reveal_partial_and_transitive_dependencies()
    {
        var line = new ModelEntity("OrderLine", [Pk("order_id"), Pk("product_id"), A("quantity"), A("product_name")]);
        var partial = DataModelLab.Check(new([line], [], [new("OrderLine", ["product_id"], ["product_name"])]));
        Assert.Equal(["2nf-partial-dependency"], partial.Findings.Select(f => f.Rule));
        Assert.Equal(DataModelLab.DependencyNotice, partial.Notice);                    // says what declared dependencies prove
        var employee = new ModelEntity("Employee", [Pk("id"), A("department_id"), A("department_name")]);
        Assert.Equal(["3nf-transitive-dependency"], Rules(new([employee], [], [new("Employee", ["department_id"], ["department_name"])])));
        Assert.Empty(Rules(new([employee], [], [new("Employee", ["id"], ["department_id"])])));   // depends on the whole key: fine
    }

    // ADR 0055 §1a: each finding says what kind of check produced it, and only declared dependencies yield 2NF or 3NF findings.
    [Fact]
    public void Findings_are_labelled_by_the_kind_of_check()
    {
        var contact = new ModelEntity("Contact", [A("phone1"), A("phone2")]);                                    // no key, and a repeating group
        var line = new ModelEntity("OrderLine", [Pk("order_id"), Pk("product_id"), A("product_name")]);
        var report = DataModelLab.Check(new([contact, line], [], [new("OrderLine", ["product_id"], ["product_name"])]));
        Assert.Equal(DataModelLab.Structural, report.Findings.Single(f => f.Rule == "primary-key").Kind);
        Assert.Equal(DataModelLab.Heuristic, report.Findings.Single(f => f.Rule == "1nf-repeating-group").Kind);
        Assert.Equal(DataModelLab.FromDeclaredDependencies, report.Findings.Single(f => f.Rule == "2nf-partial-dependency").Kind);
        Assert.Contains("\"Kind\":\"heuristic\"", System.Text.Json.JsonSerializer.Serialize(report));
        var wide = new ModelEntity("Wide", [Pk("id"), .. Enumerable.Range(0, 11).Select(i => A($"a{i}"))]);
        Assert.Equal(400, Assert.Throws<DomainException>(() => DataModelLab.Check(new([wide], [], [new("Wide", ["id"], Enumerable.Range(0, 11).Select(i => $"a{i}").ToArray())]))).StatusCode);
    }

    // E197-1: trivial dependencies and superkey determinants are never flagged; genuine partial and transitive ones still are.
    [Fact]
    public void Trivial_and_superkey_dependencies_are_not_flagged()
    {
        static IReadOnlyList<ModelFinding> Formal(ModelEntity e, ModelDependency d, ModelDependency? d2 = null) =>
            DataModelLab.Check(new([e], [], d2 is null ? [d] : [d, d2])).Findings.Where(f => f.Kind == DataModelLab.FromDeclaredDependencies).ToArray();
        Assert.Empty(Formal(new("T", [Pk("id"), A("x")]), new("T", ["x"], ["x"])));                                   // x → x is trivial
        var user = new ModelEntity("User", [Pk("id"), A("email"), A("name")]);
        Assert.Empty(Formal(user, new("User", ["email"], ["id"]), new("User", ["email"], ["name"])));                 // email is a superkey
        var mixed = Assert.Single(Formal(new("E", [Pk("id"), A("dept"), A("dept_name")]), new("E", ["dept"], ["dept", "dept_name"])));
        Assert.Equal(("3nf-transitive-dependency", true, false), (mixed.Rule, mixed.Detail.StartsWith("dept_name ", StringComparison.Ordinal),
            mixed.Detail.StartsWith("dept,", StringComparison.Ordinal)));                                             // only the nontrivial part
        var line = new ModelEntity("OrderLine", [Pk("order_id"), Pk("product_id"), A("product_name"), A("qty")]);
        Assert.Equal("2nf-partial-dependency", Assert.Single(Formal(line, new("OrderLine", ["product_id"], ["product_name"]))).Rule);
        Assert.Contains("you declared", DataModelLab.Check(new([user], [], [new("User", ["email"], ["name"])])).Notice);
    }

    // E197-2: names reaching a lookup or a finding are bounded, and a refusal doesn't echo the input.
    [Fact]
    public void Relationship_reference_and_dependency_names_are_bounded()
    {
        var huge = new string('z', 10_000); var over = new string('y', 101); var max = new string('m', 100);
        var a = new ModelEntity("A", [Pk("id")]);
        foreach (var bad in new[] { huge, over })
        {
            foreach (var model in new DataModel[] {
                new([a], [new(bad, "A", "one", "many")]), new([a], [new("A", "A", "many", "many", bad)]),
                new([new("B", [Pk("id"), new("a_id", "foreign", bad)])], []), new([a], [], [new(bad, ["id"], ["id"])]) })
            {
                var e = Assert.Throws<DomainException>(() => DataModelLab.Check(model));
                Assert.Equal(400, e.StatusCode); Assert.DoesNotContain(bad, e.Message);
            }
        }
        Assert.Equal(max + " – A", Assert.Single(DataModelLab.Check(new([a], [new(max, "A", "one", "many")])).Findings, f => f.Rule == "relationship").Entity);
    }

    [Fact]
    public void Input_is_bounded_and_malformed_models_are_refused()
    {
        int Status(DataModel m) => Assert.Throws<DomainException>(() => DataModelLab.Check(m)).StatusCode;
        Assert.Equal(400, Status(new([], [])));
        Assert.Equal(400, Status(new(Enumerable.Range(0, 21).Select(i => new ModelEntity($"E{i}", [Pk("id")])).ToArray(), [])));
        Assert.Equal(400, Status(new([new("E", Enumerable.Range(0, 31).Select(i => A($"a{i}")).ToArray())], [])));
        Assert.Equal(400, Status(new([Customer, Customer], [])));
        Assert.Equal(400, Status(new([new("E", [new ModelAttribute("x", "index")])], [])));
        Assert.Equal(400, Status(new([Customer], [], [new("Customer", ["nope"], ["name"])])));
        Assert.Equal(400, Status(new([Customer], [], [new("Ghost", ["id"], ["name"])])));
    }
}
