using System.Data.SqlClient;
using System.Net;
using System.Text;
using LearnMore.Models;
using LearnMore.Options;
using LearnMore.Services;
using LearnMore.Controllers.API;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static LearnMore.Services.MusicAlignmentValidation;

namespace LearnMore.Tests;

public sealed class MusicAlignmentAuthTests
{
    [Theory]
    [InlineData(false, "read", false, false)]
    [InlineData(true, "", false, false)]
    [InlineData(true, "gpu", false, false)]
    [InlineData(true, "read", false, true)]
    [InlineData(true, "read", true, false)]
    [InlineData(true, "write", false, true)]
    [InlineData(true, "write", true, true)]
    public async Task DedicatedCredentialsEnforceToolScope(bool enabled, string token, bool write, bool allowed)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["MusicAutomation:Enabled"]=enabled.ToString(), ["MusicAutomation:ReadToken"]=new('r',40), ["MusicAutomation:WriteToken"]=new('w',40) }).Build();
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = "Bearer " + (token switch { "read"=>new string('r',40),"write"=>new string('w',40),_=>token });
        var descriptor = new ActionDescriptor { EndpointMetadata = write ? new List<object>{ new MusicAutomationWriteAttribute() } : new() };
        var action = new ActionContext(http,new RouteData(),descriptor);
        var context = new ActionExecutingContext(action,new List<IFilterMetadata>(),new Dictionary<string,object?>(),new object());
        var ran = false;
        await new MusicAutomationAuthorizeFilter(config).OnActionExecutionAsync(context, () => { ran=true; return Task.FromResult(new ActionExecutedContext(action,new List<IFilterMetadata>(),new object())); });
        Assert.Equal(allowed,ran);
        if (!allowed) Assert.IsType(enabled ? typeof(UnauthorizedResult) : typeof(NotFoundResult),context.Result);
    }

    [Theory]
    [InlineData("http://youtube.com/watch?v=LjuJgrdh5eY")]
    [InlineData("https://youtube.com.evil.invalid/watch?v=LjuJgrdh5eY")]
    [InlineData("https://youtube.com@evil.invalid/watch?v=LjuJgrdh5eY")]
    [InlineData("https://youtube.com/watch?v=../../abc")]
    public void RejectsUnsupportedVideoSources(string value) => Assert.Throws<MusicAutomationException>(()=>MusicAlignmentStore.VideoId(value));
}

public sealed class MusicAlignmentProjectionTests
{
    [Theory]
    [InlineData(5.414, true, false)]
    [InlineData(5.420, false, false)]
    [InlineData(5.420, true, true)]
    public void WebsiteRequiresEveryMatchAndDistinctProjectedStarts(
        double secondStart, bool secondMatched, bool accepted)
    {
        const string video = "https://example.invalid/fixture";
        var lyrics = new List<LyricSegment>
        {
            new() { LyricID = 1, Japanese = "測定一", TimeStamp = 2 },
            new() { LyricID = 2, Japanese = "測定二", TimeStamp = 3 },
        };
        var snapshot = new MusicSongSnapshot("fixture", video, null, null, lyrics);
        var starts = new[] { 5.410, secondStart };
        var lines = lyrics.Select((line, i) => new RemoteHighAccuracyAlignmentClient.AlignedLyricLine(
            line.LyricID, line.Japanese, starts[i], starts[i] + 0.2, "whisperx_word_match", 1, null, i, i
        )).ToList();
        var matches = lines.Select((line, i) => new VocalOnsetDetectionService.LyricTimingAlignment(
            line.Japanese, lyrics[i].TimeStamp, line.Start, line.End, line.Score, i == 0 || secondMatched, i, i
        )).ToList();
        var response = new RemoteHighAccuracyAlignmentClient.HighAccuracyAlignResponse(
            snapshot.SongUid, video, "ja", "fixture", 10, lines, secondMatched ? 2 : 1, 2);
        var report = Build(snapshot, new(new(true, matches, null), response));

        Assert.Equal(accepted, report.Accepted);
        Assert.Equal(secondMatched ? 2 : 1, report.MatchedCount);
        Assert.Equal(new[] { 2.0, 3.0 }, lyrics.Select(line => line.TimeStamp));
        if (accepted)
            Assert.Equal(new double?[] { 5.41, 5.42 }, report.Lines.Select(line => line.After));
        else
            Assert.All(report.Lines, line => Assert.Null(line.After));
    }
}

public sealed class MusicAlignmentSqlTests : IAsyncLifetime
{
    private string? master;
    private string? connection;
    private readonly string database = "LearnMoreMusicAudit_"+Guid.NewGuid().ToString("N");
    private readonly string uid=Guid.NewGuid().ToString("D");
    private MusicAlignmentStore Store => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:DefaultConnection"]=connection }).Build());
    public async Task InitializeAsync()
    {
        var value=Environment.GetEnvironmentVariable("LEARNMORE_SQL_AUDIT");
        if(string.IsNullOrEmpty(value))return;
        var b=new SqlConnectionStringBuilder(value);
        if(!b.DataSource.StartsWith("127.0.0.1,",StringComparison.Ordinal)||b.InitialCatalog!="master")throw new InvalidOperationException("Isolated loopback SQL only");
        master=b.ConnectionString;await Exec(master,$"CREATE DATABASE [{database}]");b.InitialCatalog=database;connection=b.ConnectionString;
        await Sql("CREATE TABLE dbo.Songs(SongUid nvarchar(64) PRIMARY KEY,YouTubeVideoUrl nvarchar(512),HighAccuracyStatus nvarchar(64),HighAccuracyStatusReason nvarchar(512)); CREATE TABLE dbo.OwnershipSentinel(Id int PRIMARY KEY,Value nvarchar(100)); INSERT dbo.OwnershipSentinel VALUES(1,N'收藏與管理權限');");
        await Store.EnsureSchemaAsync();await Store.EnsureSchemaAsync();
        await Seed(uid);
    }
    private async Task Seed(string id)
    {
        await Sql($"INSERT dbo.Songs VALUES('{id}','https://www.youtube.com/watch?v=LjuJgrdh5eY','high_accuracy_needs_review',N'待驗證'); CREATE TABLE dbo.[Songs_{id}](LyricID int PRIMARY KEY,TimeStamp float,Japanese nvarchar(100),Chinese nvarchar(100),JapaneseRuby nvarchar(200),Roman nvarchar(100)); INSERT dbo.[Songs_{id}] VALUES(1,1,N'空を見上げる',N'抬頭看天空',N'<ruby>空<rt>そら</rt></ruby>を見上げる','sora o miageru'),(2,4,N'光が差し込む',N'光芒照進來',N'<ruby>光<rt>ひかり</rt></ruby>が差し込む','hikari ga sashikomu');");
    }
    public async Task DisposeAsync()
    {
        if(master==null)return;
        SqlConnection.ClearAllPools();await Exec(master,$"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
    }
    private static async Task Exec(string cs,string sql){await using var d=new SqlConnection(cs);await d.OpenAsync();using var q=new SqlCommand(sql,d);await q.ExecuteNonQueryAsync();}
    private Task Sql(string sql)=>Exec(connection!,sql);
    private async Task<string> Scalar(string sql){await using var d=new SqlConnection(connection);await d.OpenAsync();using var q=new SqlCommand(sql,d);return Convert.ToString(await q.ExecuteScalarAsync())!;}

    private async Task<MusicAlignmentJob> Verified(string? id=null,bool valid=true,bool reference=false)
    {
        var job=await Store.StartAsync(Guid.NewGuid().ToString(),id??uid,null);
        var claim=(await Store.ClaimAsync())!.Value;
        Assert.Equal(job.JobId,claim.Id);
        var snapshot=claim.Snapshot;
        var lines=snapshot.Lyrics.Select((l,i)=>new {lyricId=l.LyricID,japanese=l.Japanese,start=i==0?1.25:4.5,end=i==0?3.0:6.0,score=valid?(reference?0.97:0.95):0.1,source=reference?"marumaru_reference_audio_timing_verified":"whisperx_word_match",whisperWordStartIndex=i+1,whisperWordEndIndex=i+1}).ToArray();
        var proof=reference?new RemoteHighAccuracyAlignmentClient.ReferenceAudioEvidence("https://www.marumaru-x.com/japanese-song/play-fixture","LjuJgrdh5eY","x-37TLZcqbQ",new('a',64),0.99,0.97,12,1,0,60,60,2):null;
        var body=Serialize(new {songUid=snapshot.SongUid,youtubeUrl=snapshot.YoutubeUrl,language="ja",model=reference?"marumaru-timed-reference+recording-identity-12-windows":"kotoba-whisper+vocals-stem+whisperx",durationSeconds=reference?60:10,alignedLines=lines,matchedCount=2,totalCount=2,referenceEvidence=proof});
        var remote=new RemoteHighAccuracyAlignmentClient(Microsoft.Extensions.Options.Options.Create(new VocalOnsetDetectionOptions{UseRemoteHighAccuracyApi=true,RemoteHighAccuracyApiBaseUrl="https://example.invalid/",RemoteHighAccuracyApiToken="test-only"}),new Factory(body),NullLogger<RemoteHighAccuracyAlignmentClient>.Instance);
        await Store.CompleteAsync(job.JobId,Build(snapshot,await remote.AlignWithReportAsync(new SongLyricsProcessingSnapshot {SongUid=snapshot.SongUid,YouTubeUrl=snapshot.YoutubeUrl,Lyrics=snapshot.Lyrics})));
        return await Store.GetAsync(job.JobId);
    }
    [SqlAuditFact]
    public async Task ToolResponsesUseStableCamelCaseDespiteWebsiteDefaults()
    {
        var controller=new MusicAutomationController(Store,NullLogger<MusicAutomationController>.Instance);
        var response=Assert.IsType<JsonResult>(await controller.Start(new MusicAutomationController.StartRequest("contract",uid),CancellationToken.None));
        Assert.Equal(202,response.StatusCode);
        var options=Assert.IsType<System.Text.Json.JsonSerializerOptions>(response.SerializerSettings);
        using var json=System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(response.Value,options));
        Assert.Equal("queued",json.RootElement.GetProperty("state").GetString());
        Assert.True(json.RootElement.TryGetProperty("jobId",out _));
        Assert.False(json.RootElement.TryGetProperty("JobId",out _));
    }

    [SqlAuditFact]
    public async Task LaterInsertedLyricsAreAlignedInPlaybackOrder()
    {
        await Sql($"INSERT dbo.[Songs_{uid}] VALUES(50,2.5,N'風が吹く',N'風吹過',N'<ruby>風<rt>かぜ</rt></ruby>が吹く','kaze ga fuku')");
        var job=await Store.StartAsync("inserted-line",uid,null);
        var claim=(await Store.ClaimAsync())!.Value;
        Assert.Equal(job.JobId,claim.Id);
        Assert.Equal(new[]{1,50,2},claim.Snapshot.Lyrics.Select(x=>x.LyricID));
        Assert.Equal(new[]{1.0,2.5,4.0},claim.Snapshot.Lyrics.Select(x=>x.TimeStamp));
    }

    [SqlAuditFact]
    public async Task DurableDeduplicationAndApplyPreserveTextAndOwnership()
    {
        var first=await Store.StartAsync("initial",uid,null);
        Assert.Equal(first.JobId,(await Store.StartAsync("initial",uid,null)).JobId);
        Assert.Equal(first.JobId,(await Store.StartAsync("alias",uid,null)).JobId);
        var job=await Verified();
        var texts=await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1");
        var applied=await Store.ApplyAsync(job.JobId,job.Report!.PreviewHash);
        Assert.Equal("applied",applied.State);Assert.NotNull(applied.AppliedAt);
        Assert.Equal("1.25",await Scalar($"SELECT TimeStamp FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal(texts,await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("收藏與管理權限",await Scalar("SELECT Value FROM dbo.OwnershipSentinel WHERE Id=1"));
        Assert.Equal("high_accuracy_completed",await Scalar($"SELECT HighAccuracyStatus FROM dbo.Songs WHERE SongUid='{uid}'"));
        Assert.Equal("applied",(await Store.ApplyAsync(job.JobId,job.Report.PreviewHash)).State);
        Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
        Assert.Equal(first.JobId,(await Store.StartAsync("alias",uid,null)).JobId);
    }
    [SqlAuditFact]
    public async Task ReferenceApplyRecordsItsBasisAndPreservesEnrichmentAndOwnership()
    {
        var job=await Verified(reference:true);
        Assert.Equal("verified",job.State);
        Assert.NotNull(job.Report!.ReferenceEvidence);
        var text=await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1");
        var applied=await Store.ApplyAsync(job.JobId,job.Report.PreviewHash);
        Assert.Equal("applied",applied.State);
        Assert.StartsWith("來源同步時間校正",await Scalar($"SELECT HighAccuracyStatusReason FROM dbo.Songs WHERE SongUid='{uid}'"));
        Assert.Equal(text,await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("收藏與管理權限",await Scalar("SELECT Value FROM dbo.OwnershipSentinel WHERE Id=1"));
        Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
    }
    [SqlAuditFact]
    public async Task ConcurrentApplyCommitsExactlyOneBackup()
    {
        var job=await Verified();
        var results=await Task.WhenAll(Store.ApplyAsync(job.JobId,job.Report!.PreviewHash),Store.ApplyAsync(job.JobId,job.Report.PreviewHash));
        Assert.All(results,r=>Assert.Equal("applied",r.State));Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
    }
    [SqlAuditFact]
    public async Task AnyConcurrentSongEditRejectsTheOldPlan()
    {
        foreach(var field in new[]{"Chinese","Japanese","TimeStamp","HighAccuracyStatus","YouTubeVideoUrl"})
        {
            var id=field=="Chinese"?uid:Guid.NewGuid().ToString("D");if(id!=uid)await Seed(id);
            var job=await Verified(id);
            var change=field switch {"TimeStamp"=>$"UPDATE dbo.[Songs_{id}] SET TimeStamp=2 WHERE LyricID=1","HighAccuracyStatus"=>$"UPDATE dbo.Songs SET HighAccuracyStatus='high_accuracy_processing' WHERE SongUid='{id}'","YouTubeVideoUrl"=>$"UPDATE dbo.Songs SET YouTubeVideoUrl='https://www.youtube.com/watch?v=aaaaaaaaaaa' WHERE SongUid='{id}'",_=>$"UPDATE dbo.[Songs_{id}] SET {field}=N'已修改' WHERE LyricID=1"};
            await Sql(change);
            Assert.Equal("song_changed_since_analysis",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.ApplyAsync(job.JobId,job.Report!.PreviewHash))).Code);
        }
        Assert.Equal("0",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
    }
    [SqlAuditFact]
    public async Task ReadbackFailureRollsBackEveryTimestampAndBackup()
    {
        var job=await Verified();
        await Sql($"CREATE TRIGGER dbo.MusicAuditChange ON dbo.[Songs_{uid}] AFTER UPDATE AS BEGIN SET NOCOUNT ON; UPDATE dbo.[Songs_{uid}] SET Chinese=N'非預期變更' WHERE LyricID=1; END");
        Assert.Equal("readback_failed",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.ApplyAsync(job.JobId,job.Report!.PreviewHash))).Code);
        Assert.Equal("1",await Scalar($"SELECT TimeStamp FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("抬頭看天空",await Scalar($"SELECT Chinese FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("0",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));Assert.Equal("verified",(await Store.GetAsync(job.JobId)).State);
    }
    [SqlAuditFact]
    public async Task FailedVerificationAndIncorrectPreviewCannotApply()
    {
        var job=await Verified(valid:false);Assert.Equal("needs_review",job.State);Assert.False(job.Report!.Accepted);
        await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.ApplyAsync(job.JobId,job.Report.PreviewHash));
        Assert.Equal("1",await Scalar($"SELECT TimeStamp FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("0",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
        var good=await Verified();
        Assert.Equal("preview_changed",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.ApplyAsync(good.JobId,new string('0',64)))).Code);
    }
    [SqlAuditFact]
    public async Task LeaseRecoveryDoesNotReplayAnInterruptedInference()
    {
        var job=await Store.StartAsync("restart",uid,null);Assert.NotNull(await Store.ClaimAsync());
        await Sql("UPDATE dbo.MusicAlignmentJobs SET LeaseUntil=DATEADD(minute,-1,SYSUTCDATETIME())");
        Assert.Null(await Store.ClaimAsync());Assert.Equal("interrupted",(await Store.GetAsync(job.JobId)).State);
        Assert.Equal(job.JobId,(await Store.StartAsync("restart",uid,null)).JobId);
        Assert.NotEqual(job.JobId,(await Store.StartAsync("explicit-new-attempt",uid,null)).JobId);
    }
    [SqlAuditFact]
    public async Task VideoAndRequestIdentityCannotBeSwapped()
    {
        var job=await Store.StartAsync("video",null,"https://youtu.be/LjuJgrdh5eY");Assert.Equal(uid,job.SongUid);
        var other=Guid.NewGuid().ToString("D");await Seed(other);
        Assert.Equal("request_id_reused",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.StartAsync("video",other,null))).Code);
        Assert.Equal("song_video_mismatch",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.StartAsync("mismatch",uid,"https://youtu.be/aaaaaaaaaaa"))).Code);
        Assert.Equal("upload_song_first",(await Assert.ThrowsAsync<MusicAutomationException>(()=>Store.StartAsync("new",null,"https://youtu.be/bbbbbbbbbbb"))).Code);
    }
    [SqlAuditFact]
    public async Task LocalEvidenceImportIsAtomicIdempotentAndDoesNotChangeSong()
    {
        var snapshot = await Store.GetEvidenceSnapshotAsync(uid);
        var binding = new MusicLocalEvidenceBinding(new('a',32),Hash(snapshot),"ja");
        var report = BuildFailure(snapshot,"remote_high_accuracy_timeout") with {LocalEvidence=binding};
        var before = Serialize(snapshot);
        var jobs = await Task.WhenAll(Store.ImportEvidenceAsync("evidence-one",snapshot,report,binding),
            Store.ImportEvidenceAsync("evidence-one",snapshot,report,binding));
        Assert.Equal(jobs[0].JobId,jobs[1].JobId);
        Assert.Equal("failed",jobs[0].State);
        Assert.Equal(before,Serialize(await Store.GetEvidenceSnapshotAsync(uid)));
        Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentJobs"));
        Assert.Equal("0",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
        Assert.Null(await Store.ClaimAsync());
        Assert.Equal(jobs[0].JobId,(await Store.FindEvidenceRequestAsync("evidence-one",uid,binding))!.JobId);
        Assert.Equal("request_id_reused",(await Assert.ThrowsAsync<MusicAutomationException>(() =>
            Store.FindEvidenceRequestAsync("evidence-one",uid,binding with {Language="en"}))).Code);
    }

    [SqlAuditFact]
    public async Task LocalEvidenceRejectsChangedFullSnapshotAndActiveInference()
    {
        var snapshot = await Store.GetEvidenceSnapshotAsync(uid);
        var binding = new MusicLocalEvidenceBinding(new('a',32),Hash(snapshot),"ja");
        var report = BuildFailure(snapshot,"remote_high_accuracy_timeout") with {LocalEvidence=binding};
        await Sql($"UPDATE dbo.[Songs_{uid}] SET Chinese=N'人工更新' WHERE LyricID=1");
        Assert.Equal("song_changed_since_analysis",(await Assert.ThrowsAsync<MusicAutomationException>(() =>
            Store.ImportEvidenceAsync("changed",snapshot,report,binding))).Code);
        snapshot = await Store.GetEvidenceSnapshotAsync(uid);
        binding = binding with {SnapshotHash=Hash(snapshot)};
        report = report with {LocalEvidence=binding};
        await Store.StartAsync("active-inference",uid,null);
        Assert.Equal("song_is_processing",(await Assert.ThrowsAsync<MusicAutomationException>(() =>
            Store.ImportEvidenceAsync("blocked",snapshot,report,binding))).Code);
        Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentJobs"));
    }

    [SqlAuditFact]
    public async Task VerifiedLocalEvidenceRetainsPreviewConflictBackupAndReadback()
    {
        var snapshot = await Store.GetEvidenceSnapshotAsync(uid);
        var binding = new MusicLocalEvidenceBinding(new('a',32),Hash(snapshot),"ja");
        var lines = snapshot.Lyrics.Select((lyric,index) => new {lyricId=lyric.LyricID,japanese=lyric.Japanese,
            start=index==0?1.25:4.5,end=index==0?3.0:6.0,score=1.0,source="qwen3_asr_word_match"}).ToArray();
        var body = Serialize(new {songUid=uid,youtubeUrl=snapshot.YoutubeUrl,language="ja",
            model="qwen3-asr-pinned-local-evidence:"+new string('a',64),durationSeconds=10,
            alignedLines=lines,matchedCount=2,totalCount=2});
        var client = new RemoteHighAccuracyAlignmentClient(Microsoft.Extensions.Options.Options.Create(
            new VocalOnsetDetectionOptions {UseRemoteHighAccuracyApi=true,RemoteHighAccuracyApiBaseUrl="https://example.invalid/",
                RemoteHighAccuracyApiToken="fixture-only"}),new Factory(body),NullLogger<RemoteHighAccuracyAlignmentClient>.Instance);
        var report = Build(snapshot,await client.VerifyLocalEvidenceAsync(snapshot,binding)) with {LocalEvidence=binding};
        report = report with {PreviewHash=Hash(new {report.PreviewHash,binding})};
        var job = await Store.ImportEvidenceAsync("verified-local",snapshot,report,binding);
        Assert.Equal("verified",job.State);
        Assert.Equal(Serialize(snapshot),Serialize(await Store.GetEvidenceSnapshotAsync(uid)));
        Assert.Equal("song_is_processing",(await Assert.ThrowsAsync<MusicAutomationException>(() =>
            Store.ImportEvidenceAsync("other-local",snapshot,report,binding))).Code);
        Assert.Equal("preview_changed",(await Assert.ThrowsAsync<MusicAutomationException>(() =>
            Store.ApplyAsync(job.JobId,new('B',64)))).Code);
        var text = await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1");
        Assert.Equal("applied",(await Store.ApplyAsync(job.JobId,report.PreviewHash)).State);
        Assert.Equal("applied",(await Store.ApplyAsync(job.JobId,report.PreviewHash)).State);
        Assert.Equal(text,await Scalar($"SELECT Japanese+Chinese+JapaneseRuby+Roman FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("1.25",await Scalar($"SELECT TimeStamp FROM dbo.[Songs_{uid}] WHERE LyricID=1"));
        Assert.Equal("1",await Scalar("SELECT COUNT(*) FROM dbo.MusicAlignmentBackups"));
    }

    private sealed class Factory(string body):IHttpClientFactory { public HttpClient CreateClient(string name)=>new(new Handler(body)); }
    private sealed class Handler(string body):HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")}); }
}
