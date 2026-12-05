using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// ADR 0055 §3a and §4: the free calculators and the exercise catalogue through the real Lab routes. Full results, nothing stored, bad
// input refused, the catalogue shows tasks and inputs but no solution, and anonymous callers are refused.
public sealed class LabCalculatorRouteTests
{
    private const string Labs = LabEndpoints.Prefix + "/labs";

    private static async Task<T> Post<T>(HttpClient c, string path, object body)
    {
        using var r = await c.PostAsJsonAsync(path, body, LifeScenarioTests.Json);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }
    private static async Task<HttpStatusCode> Status(HttpClient c, string path, object body) { using var r = await c.PostAsJsonAsync(path, body, LifeScenarioTests.Json); return r.StatusCode; }

    // E217-1: raw JSON can omit or null a required collection or member; each is a 400 with a fixed message, never a server error, and
    // valid requests (including omitted optional dependencies and edges) still compute.
    [Theory]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":null}],"relationships":[]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[]}],"relationships":null}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[]}]}""")]
    [InlineData("data-model", """{"relationships":[]}""")]
    [InlineData("data-model", """{"entities":[null],"relationships":[]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[null]}],"relationships":[]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[]}],"relationships":[null]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[{"name":"id"}]}],"relationships":[],"dependencies":[null]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[{"name":"id"}]}],"relationships":[],"dependencies":[{"entity":"Order","determinant":null,"dependent":["id"]}]}""")]
    [InlineData("data-model", """{"entities":[{"name":"Order","attributes":[{"name":"id"}]}],"relationships":[],"dependencies":[{"entity":"Order","determinant":[null],"dependent":["id"]}]}""")]
    [InlineData("algorithm", """{"algorithm":"bfs","nodes":2,"edges":[null]}""")]
    [InlineData("algorithm", """{"nodes":2,"edges":[]}""")]
    [InlineData("algorithm", """{"algorithm":null,"values":[2,1]}""")]
    public async Task Missing_or_null_shapes_are_refused_as_bad_input(string route, string json)
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var response = await owner.PostAsync($"{Labs}/{route}", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Optional_dependencies_and_edges_may_be_omitted()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var model = await owner.PostAsync($"{Labs}/data-model", new StringContent("""{"entities":[{"name":"Order","attributes":[{"name":"id","key":"primary"}]}],"relationships":[]}""",
            System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, model.StatusCode);
        using var walk = await owner.PostAsync($"{Labs}/algorithm", new StringContent("""{"algorithm":"dfs","nodes":1}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, walk.StatusCode);
    }

    [Fact]
    public async Task The_calculators_return_full_results_and_refuse_bad_input()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var estimate = await Post<CapacityEstimate>(owner, $"{Labs}/capacity", new CapacityInput(1_200, 2_000, 0.5, 7, 200, 25, 2));
        Assert.Equal(8, estimate.Figures.Single(f => f.Name == "Workers").Value);                                       // ceil(7.5)
        Assert.All(estimate.Figures, f => Assert.False(string.IsNullOrWhiteSpace(f.Formula)));

        var sorted = await Post<AlgorithmTrace>(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("insertion-sort", [3, 1, 2]));
        Assert.Equal([1, 2, 3], sorted.Result.ToArray()); Assert.Equal((3, 2), (sorted.Comparisons, sorted.Swaps));
        var found = await Post<AlgorithmTrace>(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("binary-search", [1, 3, 5, 7, 9], Target: 9));
        Assert.Equal([4], found.Result.ToArray());
        var walk = await Post<AlgorithmTrace>(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("bfs", Nodes: 3, Edges: [new(0, 1), new(1, 2)]));
        Assert.Equal([0, 1, 2], walk.Result.ToArray()); Assert.Equal("done", walk.Steps[^1].Operation);
        var model = await Post<DataModelReport>(owner, $"{Labs}/data-model", LabExercises.All.Single(x => x.Key == "order-lines-model").Model!);
        Assert.Contains(model.Findings, f => f.Rule == "2nf-partial-dependency");

        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("bogo-sort", [2, 1])));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("binary-search", [1, 2])));   // no target
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("insertion-sort", Enumerable.Range(0, 33).ToArray())));
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous, $"{Labs}/capacity", new CapacityInput(1, 1, 1, 1, 1, 0, 1)));
    }

    [Fact]
    public async Task The_catalogue_shows_tasks_and_inputs_but_no_solution()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var exercises = (await owner.GetFromJsonAsync<LabExerciseView[]>($"{Labs}/exercises", LifeScenarioTests.Json))!;
        Assert.Equal(LabExercises.All.Select(x => x.Key), exercises.Select(x => x.Key));
        var orders = (await owner.GetFromJsonAsync<LabExerciseView>($"{Labs}/exercises/capacity-orders", LifeScenarioTests.Json))!;
        Assert.Equal((1_200d, 3), (orders.Capacity!.PeakRequestsPerSecond, orders.Criteria.Count));
        var json = await owner.GetStringAsync($"{Labs}/exercises/capacity-orders");
        Assert.DoesNotContain("1451.52", json); Assert.DoesNotContain("\"Figures\"", json);                         // no computed answer
        var sort = await owner.GetStringAsync($"{Labs}/exercises/insertion-sort-three");
        Assert.DoesNotContain("\"Steps\"", sort); Assert.DoesNotContain("\"Comparisons\":", sort);
        using var missing = await owner.GetAsync($"{Labs}/exercises/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
