using System.Reflection;
using KitLugia.Core;

// Sonda/teste da lógica de versão da UpdatePage (KitLugia.Core.UpdateDecision).
// 1) tabela de casos (offline, determinística)
// 2) consulta real ao GitHub com a versão desta build

int falhas = 0;

void Caso(string nome, Version local, string tag, DateTime? build, DateTime? release,
          UpdateState esperado, bool? atualizar = null)
{
    var d = UpdateDecision.Avaliar(local, tag, build, release, "KitLugia " + tag);
    bool ok = d.Estado == esperado && (atualizar is null || d.HabilitaAtualizar == atualizar);
    if (!ok) falhas++;
    Console.WriteLine($"{(ok ? "PASS" : "FALHA")}  {nome,-42} tag='{tag}' local={local} -> {d.Estado}" +
                      (ok ? "" : $"   (esperado {esperado})"));
    if (!ok) Console.WriteLine($"        msg: {d.Mensagem}");
}

var t0 = new DateTime(2026, 11, 18, 0, 47, 0);   // publicação da v2.0.66 (local)

Console.WriteLine("== 1. Tabela de decisão ==");
Caso("antigo -> existe release nova", new Version("2.0.55.0"), "v2.0.66", t0.AddDays(-9), t0, UpdateState.Atualizar, true);
Caso("mesma versao (3 vs 4 partes)", new Version("2.0.66.0"), "v2.0.66", t0, t0, UpdateState.Atualizado, false);
Caso("tag sem 'v' (2.0.65 real)", new Version("2.0.65.0"), "2.0.65", t0, t0, UpdateState.Atualizado, false);
Caso("build local a frente", new Version("2.0.70.0"), "v2.0.66", t0, t0, UpdateState.LocalMaisNovo, false);
Caso("versao igual, release 10 dias depois", new Version("2.0.66.0"), "v2.0.66", t0.AddDays(-10), t0, UpdateState.ReleasePosteriorAoBuild, false);
Caso("versao igual, release 1h depois (tolera)", new Version("2.0.66.0"), "v2.0.66", t0.AddHours(-1), t0, UpdateState.Atualizado, false);
Caso("versao igual, datas desconhecidas", new Version("2.0.66.0"), "v2.0.66", null, null, UpdateState.Atualizado, false);
Caso("tag ilegivel 'Update'", new Version("2.0.60.0"), "Update", t0, t0, UpdateState.TagIlegivel, false);
Caso("tag vazia", new Version("2.0.60.0"), "", t0, t0, UpdateState.TagIlegivel, false);
Caso("tag 'v2.0.66-beta'", new Version("2.0.60.0"), "v2.0.66-beta", t0, t0, UpdateState.Atualizar, true);
Caso("tag 'KitLugia v2.0.61'", new Version("2.0.60.0"), "KitLugia v2.0.61", t0, t0, UpdateState.Atualizar, true);
Caso("tag 'Release v2.0.61'", new Version("2.0.60.0"), "Release v2.0.61", t0, t0, UpdateState.Atualizar, true);
Caso("numerico 2.0.9 vs 2.0.10", new Version("2.0.9.0"), "v2.0.10", t0, t0, UpdateState.Atualizar, true);
Caso("major/minor maior no local", new Version("2.1.0.0"), "v2.0.99", t0, t0, UpdateState.LocalMaisNovo, false);
Caso("patch maior no remoto", new Version("2.0.9.0"), "v2.1.0", t0, t0, UpdateState.Atualizar, true);
Caso("4a parte na tag (2.0.66.1)", new Version("2.0.66.0"), "v2.0.66.1", t0, t0, UpdateState.Atualizar, true);
Caso("4a parte igual na tag", new Version("2.0.66.1"), "v2.0.66.1", t0, t0, UpdateState.Atualizado, false);

Console.WriteLine("\n== 2. ParseTag ==");
foreach (var tag in new[] { "v2.0.66", "2.0.65", "KitLugia v2.0.66", "Release v2.0.66", "v2.0.66-beta",
                            "v2.0", "2.0", "Update", "", "   ", "v", "abc", "v2.0.66.1" })
{
    var v = UpdateDecision.ParseTag(tag);
    Console.WriteLine($"  '{tag}',{(tag.Length < 8 ? "\t" : "")}\t-> {(v?.ToString() ?? "<null>")}");
}

Console.WriteLine("\n== 3. Versao desta build (single-file?) ==");
var entry = Assembly.GetEntryAssembly();
Console.WriteLine($"  EntryAssembly   : {entry?.GetName().Name} {entry?.GetName().Version}");
Console.WriteLine($"  ExecutingAssembly: {Assembly.GetExecutingAssembly().GetName().Version}");
Console.WriteLine($"  Single-file     : {(entry?.Location is { Length: 0 } ? "SIM" : "nao")}");

var buildLocal = Environment.ProcessPath is { } p && File.Exists(p) ? File.GetLastWriteTime(p) : (DateTime?)null;
Console.WriteLine($"  Data do build   : {buildLocal:dd/MM/yyyy HH:mm}");

Console.WriteLine("\n== 4. Release real do GitHub ==");
var rel = await GitHubUpdater.GetLatestReleaseAsync(forceRefresh: true);
if (rel == null)
{
    Console.WriteLine($"  FALHOU: {GitHubUpdater.LastError}");
    return falhas == 0 ? 0 : 1;
}

var releaseDate = rel.PublishedAt == DateTime.MinValue ? (DateTime?)null : rel.PublishedAt.ToLocalTime();
Console.WriteLine($"  Tag: '{rel.TagName}' | publicado: {releaseDate:dd/MM/yyyy HH:mm} | assets: {string.Join(", ", rel.Assets.Select(a => a.Name))}");

var local = Assembly.GetExecutingAssembly().GetName().Version ?? new Version("1.0.0");
var real = UpdateDecision.Avaliar(local, rel.TagName, buildLocal, releaseDate, rel.Name);
Console.WriteLine($"  Decisao para esta build: {real.Estado}");
Console.WriteLine($"  Mensagem: {real.Mensagem}");

var up = await GitHubUpdater.CheckForUpdatesAsync();
Console.WriteLine($"  GitHubUpdater.CheckForUpdatesAsync(): {up} (LastError: {GitHubUpdater.LastError ?? "-"})");

Console.WriteLine(falhas == 0 ? "\nRESULTADO: todos os casos passaram" : $"\nRESULTADO: {falhas} caso(s) falharam");
return falhas == 0 ? 0 : 1;
