using System.Text;
using System.Text.Json.Nodes;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>
/// A list that the code of 0.1.2 (a1a199c) wrote, with made-up data: saved twice, so that it has a backup. One host has an
/// approval that no longer fits where it leads.
/// </summary>
public sealed class Upgrade012Tests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store(string? folder = null) => new(folder ?? _folder, new FakeProtection());
    private string At(string name) => Path.Combine(_folder, name);

    private void Write()
    {
        File.WriteAllBytes(At("file.key"), Convert.FromBase64String("KFyuV/GcJtlQCvJQ3vMpfcRHM7wZ7JcfV1xQK2aRdtYSMv7FqppzWBTAehcsvuusrn3iwbUCQiuGgnwODgHkPA=="));
        File.WriteAllBytes(At("hosts.json"), Convert.FromBase64String("RmFzdFJlbW90ZSAxIEQ4MUIyM0ZCOUE0NUU1Rjc1MkMzNkUyQTFBOEU3RTJFQ0UzOTc3ODkxQTU4NTM3RjM3NEE5NjIzRUI5MkM5REQKewogICJob3N0cyI6IFsKICAgIHsKICAgICAgImlkIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAyMSIsCiAgICAgICJuYW1lIjogImRiMSIsCiAgICAgICJhZGRyZXNzIjogImRiMS50ZXN0IiwKICAgICAgImdyb3VwIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwMiIsCiAgICAgICJub3RlIjogIlx1NTA5OVx1OEEzQlxuXHU3QjJDXHU0RThDXHU4ODRDIiwKICAgICAgImZhdm9yaXRlIjogdHJ1ZSwKICAgICAgImFsbG93ZWQiOiAiUmRwIDg6ZGIxLnRlc3QgMzM4OSAzOm9wcyA0OmNvcnAgMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDExIgogICAgfSwKICAgIHsKICAgICAgImlkIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAyMiIsCiAgICAgICJuYW1lIjogInN0YWxlIiwKICAgICAgImFkZHJlc3MiOiAiMTkyLjAuMi43IiwKICAgICAgInBvcnQiOiAzMzkwLAogICAgICAiZ3JvdXAiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAxIiwKICAgICAgIm5vdGUiOiAiIiwKICAgICAgImFsbG93ZWQiOiAiUmRwIDk6MTkyLjAuMi42IDMzOTAgMzpvcHMgNDpjb3JwIDAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAxMSIKICAgIH0sCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMjMiLAogICAgICAibmFtZSI6ICJzaGVsbCIsCiAgICAgICJhZGRyZXNzIjogIjE5Mi4wLjIuOCIsCiAgICAgICJwcm90b2NvbCI6ICJTc2giLAogICAgICAiYWNjb3VudCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMTIiLAogICAgICAibm90ZSI6ICIiLAogICAgICAia2V5RmlsZSI6ICJDOlxca2V5c1xcaWQiLAogICAgICAiYWxsb3dlZCI6ICJTc2ggOToxOTIuMC4yLjggMjIgNDpyb290IDA6IDAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAxMiIKICAgIH0sCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMjQiLAogICAgICAibmFtZSI6ICJzY3JlZW4iLAogICAgICAiYWRkcmVzcyI6ICIyMDAxOmRiODo6MSIsCiAgICAgICJwcm90b2NvbCI6ICJWbmMiLAogICAgICAibm90ZSI6ICIiCiAgICB9CiAgXSwKICAiZ3JvdXBzIjogWwogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAxIiwKICAgICAgIm5hbWUiOiAiXHU2QjYzXHU1RjBGXHU3NEIwXHU1ODgzIiwKICAgICAgImFjY291bnQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDExIiwKICAgICAgInBsYWNlIjogIlByb2R1Y3Rpb24iCiAgICB9LAogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAyIiwKICAgICAgIm5hbWUiOiAiXHU4Q0M3XHU2NTk5XHU1RUFCIiwKICAgICAgInBhcmVudCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDEiCiAgICB9CiAgXSwKICAiYWNjb3VudHMiOiBbCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMTEiLAogICAgICAibmFtZSI6ICJcdTdEQURcdTkwNEIiLAogICAgICAidXNlciI6ICJvcHMiLAogICAgICAiZG9tYWluIjogIkNPUlAiLAogICAgICAic2VjcmV0IjogIkFRSUQiCiAgICB9LAogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDEyIiwKICAgICAgIm5hbWUiOiAibGludXgiLAogICAgICAidXNlciI6ICJyb290IiwKICAgICAgImRvbWFpbiI6ICIiLAogICAgICAic2VjcmV0IjogIkJBVUciLAogICAgICAicmVmdXNlZCI6IHRydWUsCiAgICAgICJwcm90b2NvbCI6ICJTc2giCiAgICB9CiAgXSwKICAic2VydmVycyI6IFsKICAgIHsKICAgICAgImhvc3QiOiAiMTkyLjAuMi44IiwKICAgICAgInBvcnQiOiAyMiwKICAgICAgImtpbmQiOiAic3NoLWVkMjU1MTkiLAogICAgICAiZmluZ2VycHJpbnQiOiAiU0hBMjU2Om1hZGUtdXAiCiAgICB9CiAgXQp9"));
        File.WriteAllBytes(At("hosts.backup.json"), Convert.FromBase64String("RmFzdFJlbW90ZSAxIEQ4MUIyM0ZCOUE0NUU1Rjc1MkMzNkUyQTFBOEU3RTJFQ0UzOTc3ODkxQTU4NTM3RjM3NEE5NjIzRUI5MkM5REQKewogICJob3N0cyI6IFsKICAgIHsKICAgICAgImlkIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAyMSIsCiAgICAgICJuYW1lIjogImRiMSIsCiAgICAgICJhZGRyZXNzIjogImRiMS50ZXN0IiwKICAgICAgImdyb3VwIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwMiIsCiAgICAgICJub3RlIjogIlx1NTA5OVx1OEEzQlxuXHU3QjJDXHU0RThDXHU4ODRDIiwKICAgICAgImZhdm9yaXRlIjogdHJ1ZSwKICAgICAgImFsbG93ZWQiOiAiUmRwIDg6ZGIxLnRlc3QgMzM4OSAzOm9wcyA0OmNvcnAgMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDExIgogICAgfSwKICAgIHsKICAgICAgImlkIjogIjAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAyMiIsCiAgICAgICJuYW1lIjogInN0YWxlIiwKICAgICAgImFkZHJlc3MiOiAiMTkyLjAuMi43IiwKICAgICAgInBvcnQiOiAzMzkwLAogICAgICAiZ3JvdXAiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAxIiwKICAgICAgIm5vdGUiOiAiIiwKICAgICAgImFsbG93ZWQiOiAiUmRwIDk6MTkyLjAuMi42IDMzOTAgMzpvcHMgNDpjb3JwIDAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAxMSIKICAgIH0sCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMjMiLAogICAgICAibmFtZSI6ICJzaGVsbCIsCiAgICAgICJhZGRyZXNzIjogIjE5Mi4wLjIuOCIsCiAgICAgICJwcm90b2NvbCI6ICJTc2giLAogICAgICAiYWNjb3VudCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMTIiLAogICAgICAibm90ZSI6ICIiLAogICAgICAia2V5RmlsZSI6ICJDOlxca2V5c1xcaWQiLAogICAgICAiYWxsb3dlZCI6ICJTc2ggOToxOTIuMC4yLjggMjIgNDpyb290IDA6IDAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAxMiIKICAgIH0sCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMjQiLAogICAgICAibmFtZSI6ICJzY3JlZW4iLAogICAgICAiYWRkcmVzcyI6ICIyMDAxOmRiODo6MSIsCiAgICAgICJwcm90b2NvbCI6ICJWbmMiLAogICAgICAibm90ZSI6ICIiCiAgICB9CiAgXSwKICAiZ3JvdXBzIjogWwogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAxIiwKICAgICAgIm5hbWUiOiAiXHU2QjYzXHU1RjBGXHU3NEIwXHU1ODgzIiwKICAgICAgImFjY291bnQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDExIiwKICAgICAgInBsYWNlIjogIlByb2R1Y3Rpb24iCiAgICB9LAogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAyIiwKICAgICAgIm5hbWUiOiAiXHU4Q0M3XHU2NTk5XHU1RUFCIiwKICAgICAgInBhcmVudCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDEiCiAgICB9CiAgXSwKICAiYWNjb3VudHMiOiBbCiAgICB7CiAgICAgICJpZCI6ICIwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMTEiLAogICAgICAibmFtZSI6ICJcdTdEQURcdTkwNEIiLAogICAgICAidXNlciI6ICJvcHMiLAogICAgICAiZG9tYWluIjogIkNPUlAiLAogICAgICAic2VjcmV0IjogIkFRSUQiCiAgICB9LAogICAgewogICAgICAiaWQiOiAiMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDEyIiwKICAgICAgIm5hbWUiOiAibGludXgiLAogICAgICAidXNlciI6ICJyb290IiwKICAgICAgImRvbWFpbiI6ICIiLAogICAgICAic2VjcmV0IjogIkJBVUciLAogICAgICAicmVmdXNlZCI6IHRydWUsCiAgICAgICJwcm90b2NvbCI6ICJTc2giCiAgICB9CiAgXSwKICAic2VydmVycyI6IFsKICAgIHsKICAgICAgImhvc3QiOiAiMTkyLjAuMi44IiwKICAgICAgInBvcnQiOiAyMiwKICAgICAgImtpbmQiOiAic3NoLWVkMjU1MTkiLAogICAgICAiZmluZ2VycHJpbnQiOiAiU0hBMjU2Om1hZGUtdXAiCiAgICB9CiAgXQp9"));
    }

    // The JSON comes after the first line.
    private static JsonNode Json(byte[] file) => JsonNode.Parse(Encoding.UTF8.GetString(file).Split('\n', 2)[1])!;

    /// <summary>Everything that 0.1.2 wrote is there with the same value. What 1.0 adds is not looked at.</summary>
    private static void HasAll(JsonNode? old, JsonNode? now, string at, Func<string, bool> dropped)
    {
        if (old is JsonObject map)
            foreach (var (name, value) in map)
            {
                var path = $"{at}.{name}";
                if (!dropped(path)) HasAll(value, now!.AsObject()[name], path, dropped);
            }
        else if (old is JsonArray list)
        {
            Assert.Equal(list.Count, now!.AsArray().Count);
            for (var i = 0; i < list.Count; i++) HasAll(list[i], now.AsArray()[i], $"{at}[{i}]", dropped);
        }
        else Assert.True(JsonNode.DeepEquals(old, now), $"{at}: {old?.ToJsonString()} became {now?.ToJsonString()}");
    }

    // N3. Also when another program has the lock at the start, and the list is only shown.
    [Fact]
    public void AStaleApprovalIsGoneAlsoFromAListThatIsReadWhileAnotherHasTheLock()
    {
        Write();
        var store = Store();
        store.Wait = _ => { };
        using var held = new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var list = store.Load().Inventory;
        Assert.Null(list.Hosts[1].Allowed);
        Assert.Null(list.Hosts[2].Allowed);
    }

    [Fact]
    public void NothingIsLostByTheUpgradeAndTheFilesOf012AreAsTheyWere()
    {
        Write();
        var (main, backup) = (File.ReadAllBytes(At("hosts.json")), File.ReadAllBytes(At("hosts.backup.json")));
        var (list, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        // 0.1.2 did not record the case of the SSH user. Ask again without
        // changing the account itself or any of its saved data.
        Assert.Equal(Protocol.Ssh, list.Hosts[2].Protocol);
        Assert.Equal([true, false, false, false], list.Hosts.Select(list.MaySendPassword));
        Assert.Null(list.Hosts[1].Allowed);
        Assert.Null(list.Hosts[2].Allowed);
        // Old lists keep the clipboard of 0.1.2.
        Assert.All(list.Hosts, h => Assert.True(list.SettingsOf(h).Clipboard.Value));

        var store = Store();
        Assert.True(store.Save(store.Load().Inventory));
        var saved = Json(File.ReadAllBytes(At("hosts2.json")));
        Assert.Null(saved["hosts"]![1]!["allowed"]);
        Assert.Null(saved["hosts"]![2]!["allowed"]);
        HasAll(Json(main), saved, "", path => path is ".hosts[1].allowed" or ".hosts[2].allowed");
        var host = list.Hosts[2];
        var approved = host with { Allowed = list.AllowanceFor(host) };
        Assert.True(store.Save(list with { Hosts = [.. list.Hosts.Select(h => h.Id == host.Id ? approved : h)] }));
        var reopened = Store().Load().Inventory;
        Assert.Equal([true, false, true, false], reopened.Hosts.Select(reopened.MaySendPassword));
        Assert.Equal(main, File.ReadAllBytes(At("hosts.json")));
        Assert.Equal(backup, File.ReadAllBytes(At("hosts.backup.json")));
    }
}
