using System.Net;
using Jellyfin.Plugin.Detectarr.Community;
using Jellyfin.Plugin.Detectarr.Configuration;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class CommunityTests
{
    private const int Topic = 7;

    [Theory]
    [InlineData(0, 5, true)]
    [InlineData(0, 4, false)] // too few votes
    [InlineData(1, 20, true)]
    [InlineData(1, 19, false)] // disputed
    [InlineData(30, 2, false)]
    public void RulesOutOnlyClearVotes(int yes, int no, bool expected)
        => Assert.Equal(expected, Data(new Votes(yes, no)).RulesOut(Topic, 5));

    [Fact]
    public void OneEpisodeWithTheTriggerKeepsTheShow()
        => Assert.False(Data(new Votes(0, 50), new Votes(1, 0)).RulesOut(Topic, 5));

    [Fact]
    public void MissingTopicsAreNotRuledOut()
    {
        Assert.False(Data(new Votes(0, 50)).RulesOut(Topic + 1, 5));
        Assert.False(Data().RulesOut(Topic, 5));
    }

    [Theory]
    [InlineData("nothing", new double[0])]
    [InlineData("at 21:14 he", new double[] { 1274 })]
    [InlineData("from 1:43-1:51", new double[] { 103, 6180, 111, 6660 })]
    [InlineData("1:02:03.", new double[] { 3723 })]
    [InlineData("12:34:56:78 and 10:99", new double[0])]
    public void FindsTimesInComments(string comment, double[] expected)
        => Assert.Equal(expected, CommunityData.FindTimes(comment));

    [Fact]
    public void ChecksOnlyPartsOfTheRightEpisode()
    {
        var data = Data() with { Moments = new() { [Topic] = [new(5, 6, 100, 0), new(5, 7, 200, 0), new(5, 6, 9000, 0)] } };
        Assert.Equal([(70, 160)], data.PartsToCheck([Topic], 5, 6, 3000));
        Assert.Empty(data.PartsToCheck([Topic], null, null, 3000));
    }

    [Fact]
    public async Task ReadsTheApi()
    {
        var api = new FakeApi
        {
            ["items?tmdb=1"] = """[{"id":10,"itemTypeName":"TV Show"},{"id":11,"itemTypeName":"Movie"}]""",
            ["items/11"] = """{"id":11,"topicItemStats":[{"topicId":7,"yesSum":1,"noSum":2},{"topicId":7,"yesSum":0,"noSum":3}]}""",
            ["items/11/ratings?topicId=7"] = """
                [{"yes":1,"index1":-1,"index2":-1,"position1":0,"position2":4,"position3":50,"safePosition1":0,"safePosition2":5,"safePosition3":15},
                 {"yes":1,"index1":-1,"index2":-1,"position1":-1,"position2":-1,"position3":-1,"safePosition1":null,"triggerDescription":"at 12:00"},
                 {"yes":0,"index1":-1,"index2":-1,"position1":0,"position2":9,"position3":0}]
                """
        };
        var client = new CommunityClient(new HttpClient(api), "secret", TimeSpan.Zero);

        var data = await client.GetVotesAsync(false, "1", null, default);
        Assert.Equal(11, data.TitleId);
        Assert.Equal([new Votes(1, 2), new Votes(0, 3)], data.Votes[7]);
        Assert.Equal([new ReportedMoment(-1, -1, 290, 315), new ReportedMoment(-1, -1, 720, 720)], await client.GetMomentsAsync(11, 7, default));
    }

    [Fact]
    public async Task ARefusedKeyIsReportedWithoutTheKey()
    {
        var client = new CommunityClient(new HttpClient(new FakeApi()), "wrong", TimeSpan.Zero);
        var ex = await Assert.ThrowsAsync<CommunityRefusedException>(() => client.GetTopicsAsync(default));
        Assert.DoesNotContain("wrong", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltInTriggersAreLinkedUnlessChanged()
    {
        Assert.All(new PluginConfiguration().Triggers, t => Assert.NotEqual(0, t.TopicId));
        Assert.Equal(0, new TriggerDefinition { Name = "Spider", TopicId = 0 }.TopicId);
        Assert.Equal(0, new TriggerDefinition { Name = "Clown" }.TopicId);
    }

    private static CommunityData Data(params Votes[] votes)
        => new(DateTime.UtcNow, 1, votes.Length == 0 ? [] : new() { [Topic] = votes }, []);

    private sealed class FakeApi : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _answers = [];

        public string this[string path]
        {
            set => _answers[path] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.GetValues("X-API-KEY").Single() != "secret")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            var path = request.RequestUri!.PathAndQuery["/api/v3/".Length..];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_answers[path]) });
        }
    }
}
