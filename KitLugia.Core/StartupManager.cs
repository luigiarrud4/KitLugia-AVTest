using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler; // Requer NuGet: TaskScheduler
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace KitLugia.Core
{
    [SupportedOSPlatform("windows")]
    public static class StartupManager
    {
        private const string KitLugiaStartupKey = @"Software\KitLugia\StartupApps";

        private static List<StartupAppDetails>? _cachedApps;
        private static List<StartupAppDetails>? _cachedAppsFast;
        private static DateTime _cacheTimestamp;
        private static DateTime _cacheTimestampFast;
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

        private static string MakeKey(string name, string? exePath)
        {
            string safePath = !string.IsNullOrEmpty(exePath) ? exePath : name;
            return $"{name}|{safePath}";
        }

        // Valores auxiliares do Boot Tray nunca são aplicativos. Inclui metadados
        // da origem original (Registry/Task XML), inclusive campos adicionados depois.
        private static bool IsKitLugiaMetadataValueName(string valueName)
        {
            return valueName.EndsWith("__Admin", StringComparison.OrdinalIgnoreCase)
                || valueName.EndsWith("__AdminBackup", StringComparison.OrdinalIgnoreCase)
                || valueName.Contains("__Source", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildTaskSourceTag(StartupAppDetails? sourceApp)
        {
            if (sourceApp == null || string.IsNullOrWhiteSpace(sourceApp.StartupRegistryHive)
                || string.IsNullOrWhiteSpace(sourceApp.StartupRegistryPath)
                || string.IsNullOrWhiteSpace(sourceApp.StartupRegistryValueName)) return "";
            static string Enc(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
            string kind = (sourceApp.StartupRegistryValueKind ?? RegistryValueKind.String).ToString();
            return "\n[KitLugiaSource:v1|" + Enc(sourceApp.StartupRegistryHive) + "|" + Enc(sourceApp.StartupRegistryPath)
                + "|" + Enc(sourceApp.StartupRegistryValueName) + "|" + Enc(kind) + "]";
        }

        private static void ApplyTaskSourceTag(StartupAppDetails app, string? description)
        {
            if (string.IsNullOrWhiteSpace(description)) return;
            const string marker = "[KitLugiaSource:v1|";
            int start = description.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return;
            int end = description.IndexOf(']', start);
            if (end < 0) return;
            try
            {
                string[] parts = description.Substring(start + marker.Length, end - start - marker.Length).Split('|');
                if (parts.Length != 4) return;
                static string Dec(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
                app.StartupRegistryHive = Dec(parts[0]);
                app.StartupRegistryPath = Dec(parts[1]);
                app.StartupRegistryValueName = Dec(parts[2]);
                string kind = Dec(parts[3]);
                app.StartupRegistryValueKind = Enum.TryParse(kind, out RegistryValueKind parsed) ? parsed : RegistryValueKind.String;
            }
            catch (FormatException) { Logger.LogWarning("StartupManager", "Metadados de origem da tarefa KitLugia inválidos."); }
        }

        /// <summary>
        /// Monta o comando completo a partir de uma ExecAction do Agendador.
        /// CAUSA RAIZ (Process Lasso sumia da lista): o ExecAction.Path de algumas tarefas
        /// JA vem entre aspas ("C:\Program Files\Process Lasso\processlasso.exe"). O codigo
        /// antigo embrulhava com OUTRO par de aspas (""C:\...exe"") e o ExtractCommandParts
        /// lia string VAZIA entre as duas primeiras aspas - a tarefa era descartada como
        /// "sem executavel" (28 tarefas nesta maquina, incluindo as 2 do Process Lasso).
        /// </summary>
        private static string FullCommandFromExecAction(Microsoft.Win32.TaskScheduler.ExecAction action)
        {
            string rawPath = (action.Path ?? "").Trim().Trim('"', ' ', '\t');
            string args = (action.Arguments ?? "").Trim();
            return string.IsNullOrEmpty(args) ? $"\"{rawPath}\"" : $"\"{rawPath}\" {args}";
        }

        #region StartupApproved (estado real ligado/desligado — igual ao Gerenciador de Tarefas)

        // PORTADO DO optimizerDuck (Services/UI/StartupManagerService.cs):
        // O Windows NÃO remove o valor do Run ao desabilitar um item — ele grava um flag binário em
        // Explorer\StartupApproved. Sem ler esse flag direito a lista mostrava como ATIVADO tudo que
        // o usuário tinha desligado pelo Gerenciador de Tarefas/Configurações.
        //   bytes[0] == 02 ou 06 -> habilitado
        //   bytes[0] == 03 ou 07 -> desabilitado
        //   bytes[4..12]         -> FILETIME da alteração (a data que o Gerenciador de Tarefas mostra)

        /// <summary>Interpreta o blob binário de StartupApproved (estado + data da alteração).</summary>
        private static void ParseApprovedData(byte[]? data, out bool isEnabled, out DateTime? changedUtc)
        {
            isEnabled = true;
            changedUtc = null;
            if (data == null || data.Length < 4) return;

            isEnabled = data[0] != 0x03 && data[0] != 0x07;

            if (data.Length >= 12)
            {
                try
                {
                    long fileTime = BitConverter.ToInt64(data, 4);
                    if (fileTime > 0 && fileTime <= DateTime.MaxValue.ToFileTimeUtc())
                        changedUtc = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                }
                catch { /* carimbo inválido: só o estado importa */ }
            }
        }

        /// <summary>
        /// Monta os 12 bytes que o Gerenciador de Tarefas grava: flag (02 ligado / 03 desligado) +
        /// FILETIME da alteração. O código antigo gravava zeros nos 8 últimos bytes, e aí o
        /// Gerenciador de Tarefas mostrava o item sem data de desativação.
        /// </summary>
        private static byte[] BuildApprovedData(bool enable)
        {
            var data = new byte[12];
            data[0] = enable ? (byte)0x02 : (byte)0x03;
            try { BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4); }
            catch { /* sem carimbo, só o flag */ }
            return data;
        }

        /// <summary>
        /// Subchave de StartupApproved correspondente à chave Run lida.
        /// Run/RunServices usam o blob de Run; RunOnce/RunServicesOnce o de RunOnce; e as entradas
        /// de 32 bits (WOW6432Node) têm subchave PRÓPRIA (Run32/RunOnce32) — o código antigo mandava
        /// toda entrada WOW6432Node para Run32, inclusive as de RunOnce.
        /// </summary>
        private static string ApprovedSubKeyLeaf(string runKeyPath, bool is32Bit, bool isRunOnce)
        {
            if (is32Bit) return isRunOnce ? "RunOnce32" : "Run32";
            return isRunOnce ? "RunOnce" : "Run";
        }

        private const string StartupApprovedRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

        #endregion

        #region Resolução de caminho e metadados (portado do optimizerDuck)

        /// <summary>
        /// Resolve o executável de um comando de inicialização: expande variáveis de ambiente, corta
        /// no primeiro ".exe" (descarta argumentos) e, quando o comando é só um nome, procura no PATH.
        /// Retorna null quando o arquivo não existe — quem chama não deve inventar caminho.
        /// </summary>
        public static string? ResolveExecutablePath(string? command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;

            try
            {
                string path = Environment.ExpandEnvironmentVariables(command.Trim().Trim('"', '\'', ' '));

                // Itens UWP/MSIX e comandos de shell (rundll32, cmd /c ...) não têm arquivo próprio
                if (path.StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase)) return null;

                int exeIdx = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0)
                    path = path.Substring(0, exeIdx + 4).Trim('"', '\'', ' ');

                if (File.Exists(path)) return path;

                if (!path.Contains('\\') && !path.Contains('/'))
                {
                    string? fromPath = GetFullPathFromEnvironment(path);
                    if (fromPath != null && File.Exists(fromPath)) return fromPath;
                }
            }
            catch { Logger.LogWarning("StartupManager", "Falha ao resolver caminho do comando de inicialização"); }

            return null;
        }

        /// <summary>Procura um nome de arquivo simples ("notepad.exe") nas pastas do PATH.</summary>
        public static string? GetFullPathFromEnvironment(string fileName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(fileName)) return null;
                if (File.Exists(fileName)) return Path.GetFullPath(fileName);

                string? values = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrEmpty(values)) return null;

                foreach (var dir in values.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), fileName);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { /* pasta inválida no PATH */ }
                }
            }
            catch { Logger.LogWarning("StartupManager", "Falha ao ler PATH"); }

            return null;
        }

        /// <summary>
        /// Preenche Publisher (empresa do binário), FilePath (caminho resolvido) e IconFilePath
        /// (melhor arquivo para o ícone). Roda em paralelo — é leitura de FileVersionInfo em disco,
        /// dezenas de ms por item — e só na varredura COMPLETA (a "fast" serve a primeira pintura
        /// da tela e não toca em disco).
        /// </summary>
        private static void EnrichMetadata(List<StartupAppDetails> apps)
        {
            if (apps.Count == 0) return;

            try
            {
                Parallel.ForEach(apps,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) },
                    app =>
                    {
                        try
                        {
                            string? path = ResolveExecutablePath(app.FullCommand);
                            if (path != null)
                            {
                                app.FilePath = path;

                                var fvi = FileVersionInfo.GetVersionInfo(path);
                                string? publisher = !string.IsNullOrWhiteSpace(fvi.CompanyName)
                                    ? fvi.CompanyName
                                    : fvi.FileDescription;
                                if (!string.IsNullOrWhiteSpace(publisher))
                                    app.Publisher = publisher.Trim();
                            }

                            // Ícone do item. O binário do comando nem sempre é o "exe de verdade":
                            // launchers (Update.exe do Discord, bootstrap, launcher) costumam não ter
                            // ícone e o app está na pasta ao lado. Por isso a busca na pasta roda
                            // SEMPRE — o que já veio pronto (logo de pacote UWP) é respeitado.
                            if (string.IsNullOrWhiteSpace(app.IconFilePath))
                            {
                                string? pasta = (path != null ? Path.GetDirectoryName(path) : null)
                                                ?? FolderFromCommand(app.FullCommand);

                                string? candidata = null;
                                bool nomeBate = false;
                                if (!string.IsNullOrWhiteSpace(pasta))
                                    candidata = FindBestIconFile(pasta, app.Name, out nomeBate);

                                app.IconFilePath = path != null
                                    ? (nomeBate && candidata != null && !EhBinarioDoSistema(path) &&
                                       !candidata.Equals(path, StringComparison.OrdinalIgnoreCase)
                                        ? candidata   // achou o app pelo nome na pasta: ícone melhor
                                        : path)       // nada melhor: o próprio binário
                                    : (candidata ?? "");
                            }
                        }
                        catch { /* binário sem metadados / acesso negado */ }
                    });
            }
            catch { Logger.LogWarning("StartupManager", "Falha ao enriquecer metadados da inicialização"); }
        }

        /// <summary>
        /// Pasta onde o comando de inicialização aponta (o executável pode nem existir mais — o
        /// caminho cru ainda diz onde o app morava).
        /// </summary>
        private static string? FolderFromCommand(string? command)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(command)) return null;
                string raw = Environment.ExpandEnvironmentVariables(command.Trim().Trim('"', '\'', ' '));

                int exeIdx = raw.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx > 0) raw = raw.Substring(0, exeIdx + 4).Trim('"', '\'', ' ');

                string? dir = Path.GetDirectoryName(raw);
                return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) ? dir : null;
            }
            catch { Logger.LogWarning("StartupManager", "Falha ao achar pasta do comando"); }

            return null;
        }

        /// <summary>
        /// Encontra o arquivo com MELHOR chance de ter um ícone de verdade na pasta do app:
        /// procura na raiz + uma camada das subpastas comuns (bin, app, x64...), sem recursão
        /// infinita, e pontua as candidatas: .ico com nome do app &gt; .exe com nome do app &gt; .exe
        /// com nome da pasta &gt; qualquer .ico/.exe não-lixo (uninstall/setup/update são ignorados).
        /// Sem candidata decente retorna null — aí o chamador usa o ícone genérico mesmo.
        /// </summary>
        public static string? FindBestIconFile(string? folder, string? appName)
            => FindBestIconFile(folder, appName, out _);

        /// <summary>
        /// Encontra o arquivo com MELHOR chance de ter o ícone do app. Olha não só a pasta exata
        /// onde o comando aponta, mas também as vizinhas e a pasta de cima — instalação de app com
        /// launcher fica assim: Discord\Update.exe é o item de inicialização e
        /// Discord\app-1.0.9\Discord.exe é o app de verdade, com o ícone.
        ///
        /// Pontuação: nome igual ao do app &gt; começa com o nome do app &gt; nome igual ao da pasta
        /// &gt; qualquer .ico &gt; qualquer .exe. Cada nível de distância da pasta do item tira
        /// pontos, então um vizinho não passa por cima de um acerto na própria pasta. Lixo conhecido
        /// (uninstall/setup/update/redist/crash) é ignorado: esses nunca têm o ícone do app.
        /// </summary>
        public static string? FindBestIconFile(string? folder, string? appName, out bool nomeBate)
        {
            nomeBate = false;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

            string alvo = NomeLimpo(appName);
            string tokenAlvo = PrimeiroToken(alvo);
            string nomePasta = Path.GetFileName(
                folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";

            var opts = new System.IO.EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            string? melhor = null;
            int melhorPontos = 0;

            foreach (var (dir, distancia) in PastasCandidatas(folder, opts))
            {
                string[] arquivos;
                try { arquivos = Directory.GetFiles(dir, "*", opts); }
                catch { continue; }

                foreach (var f in arquivos)
                {
                    try
                    {
                        string ext = Path.GetExtension(f);
                        bool ehIco = ext.Equals(".ico", StringComparison.OrdinalIgnoreCase);
                        bool ehExe = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
                        bool ehDll = ext.Equals(".dll", StringComparison.OrdinalIgnoreCase);
                        if (!ehIco && !ehExe && !ehDll) continue;

                        string nome = Path.GetFileNameWithoutExtension(f) ?? "";
                        if (NomeDeLixo(nome)) continue;

                        int pontos = ehIco ? 40 : ehExe ? 34 : 20;
                        bool bateu = false;

                        if (alvo.Length > 0 && nome.Equals(alvo, StringComparison.OrdinalIgnoreCase))
                        { pontos += 70; bateu = true; }
                        else if (alvo.Length > 0 && nome.StartsWith(alvo, StringComparison.OrdinalIgnoreCase))
                        { pontos += 45; bateu = true; }
                        else if (nomePasta.Length > 0 && nome.Equals(nomePasta, StringComparison.OrdinalIgnoreCase))
                        { pontos += 40; bateu = true; }
                        else if (nomePasta.Length > 0 && nome.StartsWith(nomePasta, StringComparison.OrdinalIgnoreCase))
                        { pontos += 25; bateu = true; }
                        // Primeira palavra do nome do app é EXATAMENTE o arquivo: cobre
                        // "Opera GX scheduled Autoupdate" -> opera.exe na pasta de cima.
                        // Exige igualdade (não prefixo) para não pescar msedgewebview2.exe
                        // num item "msedge_cleanup", por exemplo.
                        else if (tokenAlvo.Length >= 3 && nome.Equals(tokenAlvo, StringComparison.OrdinalIgnoreCase))
                        { pontos += 35; bateu = true; }
                        else if (ehIco) pontos += 10;

                        // DLL nunca manda trocar o ícone de um exe que já existe (ícone de DLL
                        // vira o genérico do Windows), mas continua valendo quando não há exe.
                        if (ehDll) bateu = false;

                        // Longe do item custa caro: só ganha se o nome bater de verdade.
                        pontos -= distancia * 6;

                        if (pontos > melhorPontos)
                        {
                            melhorPontos = pontos;
                            melhor = f;
                            nomeBate = bateu;
                        }
                    }
                    catch { /* arquivo inacessível */ }
                }
            }

            return melhorPontos >= 30 ? melhor : null;
        }

        /// <summary>
        /// Binário do próprio Windows (System32/SysWOW64/Windows): nesses não vale trocar o ícone
        /// por um vizinho de nome parecido — o exe do item já tem o ícone certo.
        /// </summary>
        private static bool EhBinarioDoSistema(string path)
        {
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                return !string.IsNullOrWhiteSpace(win) &&
                       path.StartsWith(win.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                                       StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// Pastas visitadas na busca de ícone, com a distância até a pasta do item:
        /// 0 = a própria pasta, 1 = subpastas (app-1.0.x, current, bin...), 2 = pasta de cima,
        /// 3 = subpastas da pasta de cima. Os limites evitam varredura grande em pasta compartilhada.
        /// </summary>
        private static IEnumerable<(string Dir, int Distancia)> PastasCandidatas(
            string folder, System.IO.EnumerationOptions opts)
        {
            var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { folder };
            yield return (folder, 0);

            string[] subs;
            try { subs = Directory.GetDirectories(folder, "*", opts); }
            catch { subs = Array.Empty<string>(); }

            int limite = 0;
            foreach (var sub in subs)
            {
                if (++limite > 80) break;
                if (vistos.Add(sub)) yield return (sub, 1);
            }

            string? pai;
            try
            {
                pai = Path.GetDirectoryName(
                    folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch { pai = null; }

            if (pai == null || !Directory.Exists(pai) || RaizConhecida(pai)) yield break;

            if (vistos.Add(pai)) yield return (pai, 2);

            try { subs = Directory.GetDirectories(pai, "*", opts); }
            catch { subs = Array.Empty<string>(); }

            limite = 0;
            foreach (var sub in subs)
            {
                if (++limite > 60) break;
                if (vistos.Add(sub)) yield return (sub, 3);
            }
        }

        /// <summary>
        /// Pastas genéricas demais para se confiar num ícone achado dentro: procurar em
        /// Program Files ou na raiz do perfil pegaria o ícone de outro app.
        /// </summary>
        private static bool RaizConhecida(string pasta)
        {
            try
            {
                string p = Path.GetFullPath(pasta).TrimEnd(Path.DirectorySeparatorChar);
                string[] raizes =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                };

                foreach (var r in raizes)
                {
                    if (string.IsNullOrWhiteSpace(r)) continue;
                    if (p.Equals(r.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return p.Length <= 3 && p.EndsWith(':');   // raiz de drive (C:)
            }
            catch { return true; }
        }

        /// <summary>Nome do app sem os sufixos do KitLugia e sem extensão, para comparar com arquivos.</summary>
        private static string NomeLimpo(string? nome)
        {
            if (string.IsNullOrWhiteSpace(nome)) return "";
            string s = nome.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
            return s.Trim();
        }

        /// <summary>
        /// Primeira palavra "de verdade" do nome do app (ignora conectivos e palavras genéricas:
        /// "Opera GX scheduled Autoupdate" -> "Opera"; "Microsoft OneDrive" -> "Microsoft").
        /// </summary>
        private static string PrimeiroToken(string nome)
        {
            if (string.IsNullOrWhiteSpace(nome)) return "";

            string[] ignorar = { "the", "app", "apps", "service", "services", "update", "updater",
                                "autoupdate", "launcher", "bootstrap", "helper", "agent", "scheduled" };

            foreach (var palavra in nome.Split(new[] { ' ', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (palavra.Length < 3) continue;
                if (Array.Exists(ignorar, i => i.Equals(palavra, StringComparison.OrdinalIgnoreCase))) continue;
                return palavra;
            }

            return "";
        }

        /// <summary>Arquivos que nunca carregam o ícone do app.</summary>
        private static bool NomeDeLixo(string nome)
        {
            if (nome.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.StartsWith("setup", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.StartsWith("update", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.StartsWith("install", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.Contains("install", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.Contains("redist", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.Contains("crash", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.Contains("report", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.StartsWith("dx", StringComparison.OrdinalIgnoreCase)) return true;
            if (nome.Equals("elevate", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        #endregion

        private static void InvalidateCache()
        {
            _cachedApps = null;
            _cachedAppsFast = null;
        }

        private static List<StartupAppDetails> GetCachedApps()
        {
            if (_cachedApps != null && (DateTime.UtcNow - _cacheTimestamp) < CacheLifetime)
                return _cachedApps;
            _cachedApps = BuildAppList(false);
            _cacheTimestamp = DateTime.UtcNow;
            return _cachedApps;
        }

        private static List<StartupAppDetails> GetCachedAppsFast()
        {
            if (_cachedAppsFast != null && (DateTime.UtcNow - _cacheTimestampFast) < CacheLifetime)
                return _cachedAppsFast;
            _cachedAppsFast = BuildAppList(true);
            _cacheTimestampFast = DateTime.UtcNow;
            return _cachedAppsFast;
        }

        public static List<StartupAppDetails> GetStartupAppsFast()
        {
            return GetCachedAppsFast();
        }

        private static StartupAppDetails? FindAppByName(string appName)
        {
            var all = GetCachedApps();

            // Remove sufixo [Desabilitado] para busca
            string cleanName = appName.Replace(" [Desabilitado]", "").Trim();

            var exact = all.FirstOrDefault(a => a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase)
                                             || a.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase)
                                             // Itens do backup RemovedApps aparecem como "Nome [Desabilitado]"
                                             // (BuildAppList secao 8): comparar o nome sem o sufixo tambem, para o
                                             // clique em "Habilitar" cair no match EXATO e nao no parcial.
                                             || a.Name.Replace(" [Desabilitado]", "").Trim().Equals(cleanName, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            // Fallback: busca por nome de arquivo (sem extensão) no comando
            var byFile = all.FirstOrDefault(a =>
            {
                if (string.IsNullOrEmpty(a.FullCommand)) return false;
                string fileName = Path.GetFileNameWithoutExtension(a.FullCommand.Trim('"'));
                return fileName.Equals(cleanName, StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals(appName, StringComparison.OrdinalIgnoreCase);
            });
            if (byFile != null) return byFile;

            // Fallback: busca parcial
            return all.FirstOrDefault(a =>
                a.Name.IndexOf(appName, StringComparison.OrdinalIgnoreCase) >= 0
                || a.Name.IndexOf(cleanName, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        #region Leitura e Análise

        public static List<StartupAppDetails> GetStartupAppsWithDetails(bool bypassElevationCheck = false)
        {
            if (!bypassElevationCheck)
                return GetCachedApps();
            // For write operations, refresh cache
            InvalidateCache();
            return GetCachedApps();
        }

        private static List<StartupAppDetails> BuildAppList(bool fast = false)
        {

            // Chave composta: Name + ExePath para evitar colisões (ex: "Update" de apps diferentes)
            var apps = new Dictionary<string, StartupAppDetails>(80, StringComparer.OrdinalIgnoreCase);

            // Lista de caminhos elevados para verificar se um app do registro já tem uma tarefa admin correspondente
            var elevatedTaskPaths = GetElevatedTaskExecutablePaths();

            // --- 1. PROCESSAR PASTAS DE INICIALIZAÇÃO ---
            Action<string, bool> processFolder = (folder, isCommon) =>
            {
                if (!Directory.Exists(folder)) return;
                RegistryKey baseKey = isCommon ? Registry.LocalMachine : Registry.CurrentUser;
                using var approvedKey = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");

                foreach (var file in Directory.GetFiles(folder))
                {
                    try
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        string commandLine = GetCommandLineFromShortcut(file);
                        ExtractCommandParts(commandLine, out string? exePath, out _);
                        string key = MakeKey(name, exePath);
                        if (apps.ContainsKey(key)) continue;

                        // Tenta ler o status do StartupApproved com .lnk e .ink
                        string fileName = Path.GetFileName(file);
                        byte[]? value = approvedKey?.GetValue(fileName) as byte[];
                        if (value == null && fileName.EndsWith(".ink", StringComparison.OrdinalIgnoreCase))
                        {
                            string lnkVariant = Path.ChangeExtension(fileName, ".lnk");
                            value = approvedKey?.GetValue(lnkVariant) as byte[];
                        }
                        if (value == null && fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        {
                            string inkVariant = Path.ChangeExtension(fileName, ".ink");
                            value = approvedKey?.GetValue(inkVariant) as byte[];
                        }
                        ParseApprovedData(value, out bool isEnabled, out DateTime? changed);

                        bool runsElevated = exePath != null && elevatedTaskPaths.Contains(exePath);
                        var status = !isEnabled ? StartupStatus.Disabled : (runsElevated ? StartupStatus.Elevated : StartupStatus.Enabled);

                        apps.Add(key, new StartupAppDetails(name, commandLine, folder, status)
                        {
                            StateChangeDate = changed,
                            RunsElevated = runsElevated
                        });
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            };

            // --- 2. PROCESSAR REGISTRO (RUN / RUNONCE) ---
            Action<RegistryKey, string, string[]> processRegistryKeys = (baseKey, locationPrefix, paths) =>
            {
                foreach (var path in paths)
                {
                    using var key = baseKey.OpenSubKey(path);
                    if (key == null) continue;

                    string approvedKeyPath = $"{StartupApprovedRoot}\\{ApprovedSubKeyLeaf(path,
                        locationPrefix.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase),
                        path.Contains("Once", StringComparison.OrdinalIgnoreCase))}";
                    using var approvedKey = baseKey.OpenSubKey(approvedKeyPath);

                    foreach (var valueName in key.GetValueNames())
                    {
                        if (string.IsNullOrEmpty(valueName)) continue;
                        var commandLine = key.GetValue(valueName)?.ToString() ?? "";

                        ExtractCommandParts(commandLine, out string? exePath, out _);
                        // Mesmo nome/comando pode existir simultaneamente em HKCU, HKLM e WOW6432Node.
                        // A origem faz parte da identidade para que a UI possa operar cada entrada isoladamente.
                        string keyName = MakeKey(valueName, $"{exePath}|{locationPrefix}|{path}");
                        if (apps.ContainsKey(keyName)) continue;

                        ParseApprovedData(approvedKey?.GetValue(valueName) as byte[], out bool isEnabled, out DateTime? changed);

                        bool runsElevated = exePath != null && elevatedTaskPaths.Contains(exePath);
                        var status = !isEnabled ? StartupStatus.Disabled : (runsElevated ? StartupStatus.Elevated : StartupStatus.Enabled);

                        apps.Add(keyName, new StartupAppDetails(valueName, commandLine, $"{locationPrefix}\\{path}", status)
                        {
                            StateChangeDate = changed,
                            RunsElevated = runsElevated,
                            StartupRegistryHive = locationPrefix.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ? "HKLM" : "HKCU",
                            StartupRegistryPath = path,
                            StartupRegistryValueName = valueName,
                            StartupRegistryValueKind = key.GetValueKind(valueName)
                        });
                    }
                }
            };

            processFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), false);
            processFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), true);

            // --- 1-B. AutorunsDisabled nas duas pastas (usuário e todos os usuários) ---
            foreach (string startupRoot in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)
            })
            {
                try
                {
                    string disabledFolder = Path.Combine(startupRoot, "AutorunsDisabled");
                    if (!Directory.Exists(disabledFolder)) continue;
                    foreach (var file in Directory.GetFiles(disabledFolder))
                    {
                        try
                        {
                            string name = Path.GetFileNameWithoutExtension(file);
                            string commandLine = GetCommandLineFromShortcut(file);
                            ExtractCommandParts(commandLine, out string? exePath, out _);
                            string key = MakeKey(name, exePath ?? commandLine);
                            if (apps.ContainsKey(key)) continue;
                            apps.Add(key, new StartupAppDetails($"{name} [Desabilitado]", commandLine, disabledFolder, StartupStatus.Disabled));
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
                catch { Logger.LogWarning("StartupManager", "Falha ao ler pasta AutorunsDisabled"); }
            }
            string[] regPaths = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunServices",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunServicesOnce"
            };
            string[] policyPaths = { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run" };
            processRegistryKeys(Registry.CurrentUser, "HKCU", regPaths);
            processRegistryKeys(Registry.CurrentUser, "HKCU", policyPaths);
            processRegistryKeys(Registry.LocalMachine, "HKLM", regPaths);
            processRegistryKeys(Registry.LocalMachine, "HKLM", policyPaths);
            if (Environment.Is64BitOperatingSystem)
            {
                string[] wow64Paths = {
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunServices",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunServicesOnce"
                };
                processRegistryKeys(Registry.LocalMachine, @"HKLM\WOW6432Node", wow64Paths);
                // Winlogon Userinit (HKLM) - contém lista de executáveis separados por vírgula
                try
                {
                    using var userinitKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
                    if (userinitKey != null)
                    {
                        string userinit = userinitKey.GetValue("Userinit") as string ?? "";
                        if (!string.IsNullOrEmpty(userinit))
                        {
                            var parts = userinit.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                            foreach (var part in parts)
                            {
                                if (!part.Contains("userinit.exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    ExtractCommandParts(part, out string? upExePath, out _);
                                    string upKey = MakeKey($"Userinit: {Path.GetFileName(part)}", upExePath ?? part);
                                    if (!apps.ContainsKey(upKey))
                                        apps.Add(upKey, new StartupAppDetails($"Userinit: {Path.GetFileName(part)}", part, @"HKLM\SOFTWARE\...\Winlogon\Userinit", StartupStatus.Enabled));
                                }
                            }
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // --- 3. PROCESSAR TAREFAS DO AGENDADOR (KITLUGIA) ---
            try
            {
                using (var ts = new TaskService())
                {
                    var lugiaTasks = ts.RootFolder.Tasks.Where(t => t.Name.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase));

                    foreach (var task in lugiaTasks)
                    {
                        string rawName = task.Name;
                        // A tarefa NonAdmin é o mecanismo de execução do item já listado
                        // na chave do Boot Tray. Exibi-la também como uma origem independente
                        // cria duas linhas para o mesmo aplicativo (uma "Agendador" e outra
                        // "KitLugia Boot Tray"). A chave do Tray é a fonte de apresentação;
                        // tarefas órfãs continuam visíveis para permitir diagnóstico/limpeza.
                        if (rawName.StartsWith("KitLUGIA_NonAdmin_", StringComparison.OrdinalIgnoreCase))
                        {
                            string trayAppName = rawName["KitLUGIA_NonAdmin_".Length..];
                            try
                            {
                                using var trayKey = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey);
                                if (trayKey?.GetValue(trayAppName) != null)
                                    continue;
                            }
                            catch (Exception ex)
                            {
                                Logger.LogWarning("StartupManager", $"Não foi possível conferir o espelho Boot Tray de '{trayAppName}': {ex.Message}");
                            }
                        }
                        string cleanName = rawName
                            .Replace("KitLUGIA_Elevated_", "")
                            .Replace("KitLUGIA_Delayed_", "")
                            .Replace("KitLUGIA_NonAdmin_", "");

                        string fullCommand = "";
                        if (task.Definition.Actions.OfType<ExecAction>().FirstOrDefault() is ExecAction action)
                        {
                            fullCommand = FullCommandFromExecAction(action);
                        }

                        bool isTaskEnabled = task.Enabled;
                        StartupStatus status;

                        if (!isTaskEnabled)
                            status = StartupStatus.Disabled;
                        else if (rawName.Contains("Elevated"))
                            status = StartupStatus.Elevated;
                        else if (rawName.Contains("NonAdmin"))
                            status = StartupStatus.TurboBootNormal;
                        else
                            status = StartupStatus.Enabled;

                        ExtractCommandParts(fullCommand, out string? exePath, out _);
                        var taskApp = new StartupAppDetails(cleanName, fullCommand, "Agendador de Tarefas (KitLugia)", status)
                        {
                            RunsElevated = rawName.Contains("Elevated", StringComparison.OrdinalIgnoreCase),
                            StartupTaskPath = task.Path
                        };
                        ApplyTaskSourceTag(taskApp, task.Definition.RegistrationInfo.Description);

                        // Preferir a identidade original guardada na tarefa; sem metadados
                        // (tarefas antigas), exigir também o mesmo comando para não anexar uma
                        // tarefa a outra entrada homônima de HKCU/HKLM.
                        var existingEntry = apps.Values.FirstOrDefault(a =>
                            a.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase)
                            && (taskApp.StartupRegistryHive != null
                                ? string.Equals(a.StartupRegistryHive, taskApp.StartupRegistryHive, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(a.StartupRegistryPath, taskApp.StartupRegistryPath, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(a.StartupRegistryValueName, taskApp.StartupRegistryValueName, StringComparison.OrdinalIgnoreCase)
                                : string.Equals(a.FullCommand, fullCommand, StringComparison.OrdinalIgnoreCase)));
                        if (existingEntry != null)
                        {
                            existingEntry.Status = status;
                            existingEntry.Location = "Agendador de Tarefas (KitLugia)";
                            existingEntry.RunsElevated = rawName.Contains("Elevated", StringComparison.OrdinalIgnoreCase);
                            existingEntry.StartupTaskPath = task.Path;
                            ApplyTaskSourceTag(existingEntry, task.Definition.RegistrationInfo.Description);
                        }
                        else
                        {
                            string key = MakeKey(cleanName, exePath ?? fullCommand);
                            if (!apps.ContainsKey(key)) apps[key] = taskApp;
                        }
                    }
                }
            }
            catch { /* Ignora erros de permissão */ }

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey);
                if (key != null)
                {
                    foreach (var valueName in key.GetValueNames())
                    {
                        if (IsKitLugiaMetadataValueName(valueName)) continue;

                        if (valueName.EndsWith("__Backup", StringComparison.OrdinalIgnoreCase))
                        {
                            string disabledName = valueName[..^"__Backup".Length];
                            if (string.IsNullOrWhiteSpace(disabledName)) continue;
                            string disabledCommand = key.GetValue(valueName)?.ToString() ?? "";
                            if (string.IsNullOrWhiteSpace(disabledCommand)) continue;
                            bool wasAdmin = key.GetValue(disabledName + "__AdminBackup")?.ToString() != "0";
                            var disabledApp = new StartupAppDetails($"{disabledName} [Desabilitado]", disabledCommand,
                                "Turbo Boot (KitLugia)", StartupStatus.Disabled)
                            {
                                BootTrayRunAsAdmin = wasAdmin,
                                StartupRegistryHive = key.GetValue(disabledName + "__SourceHiveBackup")?.ToString(),
                                StartupRegistryPath = key.GetValue(disabledName + "__SourcePathBackup")?.ToString(),
                                StartupRegistryValueName = key.GetValue(disabledName + "__SourceValueNameBackup")?.ToString(),
                                StartupRegistryValueKind = Enum.TryParse(key.GetValue(disabledName + "__SourceKindBackup")?.ToString(), out RegistryValueKind disabledKind)
                                    ? disabledKind : null
                            };
                            ExtractCommandParts(disabledCommand, out string? disabledExe, out _);
                            string disabledKey = MakeKey(disabledName,
                                $"{disabledExe ?? disabledCommand}|{disabledApp.StartupRegistryHive}|{disabledApp.StartupRegistryPath}");
                            if (!apps.ContainsKey(disabledKey)) apps[disabledKey] = disabledApp;
                            continue;
                        }

                        var commandLine = key.GetValue(valueName)?.ToString() ?? "";
                        bool isAdmin = key.GetValue(valueName + "__Admin")?.ToString() != "0";
                        var status = isAdmin ? StartupStatus.TurboBoot : StartupStatus.TurboBootNormal;
                        string? sourceHive = key.GetValue(valueName + "__SourceHive")?.ToString();
                        string? sourcePath = key.GetValue(valueName + "__SourcePath")?.ToString();
                        string? sourceValueName = key.GetValue(valueName + "__SourceValueName")?.ToString();
                        RegistryValueKind? sourceKind = Enum.TryParse(key.GetValue(valueName + "__SourceKind")?.ToString(), out RegistryValueKind sourceKindValue)
                            ? sourceKindValue : null;
                        ExtractCommandParts(commandLine, out string? exePath, out _);
                        var existingEntry = apps.Values.FirstOrDefault(a =>
                            a.Name.Equals(valueName, StringComparison.OrdinalIgnoreCase)
                            && (sourceHive != null
                                ? string.Equals(a.StartupRegistryHive, sourceHive, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(a.StartupRegistryPath, sourcePath, StringComparison.OrdinalIgnoreCase)
                                    && string.Equals(a.StartupRegistryValueName, sourceValueName, StringComparison.OrdinalIgnoreCase)
                                : string.Equals(a.FullCommand, commandLine, StringComparison.OrdinalIgnoreCase)));
                        if (existingEntry != null)
                        {
                            existingEntry.Status = status;
                            existingEntry.BootTrayRunAsAdmin = isAdmin;
                            existingEntry.Location = "Turbo Boot (KitLugia)";
                            existingEntry.StartupRegistryHive = sourceHive;
                            existingEntry.StartupRegistryPath = sourcePath;
                            existingEntry.StartupRegistryValueName = sourceValueName;
                            existingEntry.StartupRegistryValueKind = sourceKind;
                        }
                        else
                        {
                            string lugiaKey = MakeKey(valueName, $"{exePath ?? commandLine}|{sourceHive}|{sourcePath}");
                            var app = new StartupAppDetails(valueName, commandLine, "Turbo Boot (KitLugia)", status)
                            {
                                BootTrayRunAsAdmin = isAdmin,
                                StartupRegistryHive = sourceHive,
                                StartupRegistryPath = sourcePath,
                                StartupRegistryValueName = sourceValueName,
                                StartupRegistryValueKind = sourceKind
                            };
                            if (!apps.ContainsKey(lugiaKey)) apps[lugiaKey] = app;
                        }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 4. WMI Win32_StartupCommand (captura apps de todas as origens, SEMPRE) ---
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\cimv2",
                    "SELECT Name, Command, Location, User FROM Win32_StartupCommand");
                foreach (ManagementObject obj in searcher.Get())
                {
                    try
                    {
                        string? name = obj["Name"]?.ToString();
                        string? command = obj["Command"]?.ToString();
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(command)) continue;

                        // Resolve .lnk/.ink shortcuts to full path
                        string ext = Path.GetExtension(command);
                        if ((ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ink", StringComparison.OrdinalIgnoreCase)) && !command.Contains("\\"))
                        {
                            string sf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), command);
                            if (File.Exists(sf)) command = GetCommandLineFromShortcut(sf);
                        }

                        string? location = obj["Location"]?.ToString();
                        ExtractCommandParts(command, out string? exePath, out _);
                        bool alreadyRepresented = apps.Values.Any(a =>
                            a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(a.ExePath, exePath ?? "", StringComparison.OrdinalIgnoreCase));
                        string key = MakeKey(name, exePath ?? command);
                        if (!alreadyRepresented && !apps.ContainsKey(key))
                            apps[key] = new StartupAppDetails(name, command, $"Startup: {location ?? "WMI"}", StartupStatus.Enabled);
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 5. HKCU\...\Windows\Load e Windows\Run (apps antigos) ---
            try
            {
                using var winKey = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows");
                if (winKey != null)
                {
                    foreach (var valName in new[] { "Load", "Run" })
                    {
                        string cmd = winKey.GetValue(valName) as string ?? "";
                        if (string.IsNullOrWhiteSpace(cmd)) continue;
                        ExtractCommandParts(cmd, out string? exePath, out _);
                        string k = MakeKey(Path.GetFileNameWithoutExtension(cmd), exePath ?? cmd);
                        if (!apps.ContainsKey(k))
                            apps[k] = new StartupAppDetails(Path.GetFileName(cmd), cmd, $"HKCU\\Windows\\{valName}", StartupStatus.Enabled);
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 6. TAREFAS EXTERNAS DO AGENDADOR (não-KitLUGIA) ---
            if (!fast)
            {
                try
                {
                    var externalTasks = GetExternalTaskSchedulerApps();
                    foreach (var task in externalTasks)
                    {
                        ExtractCommandParts(task.FullCommand, out string? exePath, out _);
                        string key = MakeKey(task.Name, exePath ?? task.FullCommand);
                        if (!apps.ContainsKey(key))
                            apps[key] = task;
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                // --- 7. UWP / Modern Store Apps (apenas Task Scheduler) ---
                try
                {
                    var uwpApps = GetUWPStartupApps();
                    foreach (var app in uwpApps)
                    {
                        ExtractCommandParts(app.FullCommand, out string? exePath, out _);
                        string key = MakeKey(app.Name, exePath ?? app.FullCommand);
                        if (!apps.ContainsKey(key))
                            apps[key] = app;
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // Remove WMI duplicates that have incomplete/broken paths
            var wmiDuplicates = apps.Values
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.Skip(1).Where(a => a.Location.StartsWith("Startup:") && (a.ExePath == null || a.ExePath == a.Name || a.ExePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !a.ExePath.Contains("\\"))))
                .ToList();
            foreach (var dup in wmiDuplicates)
            {
                string dupKey = MakeKey(dup.Name, dup.FullCommand);
                apps.Remove(dupKey);
            }

            // --- 6. RUNONCEEX (executado uma vez ao logon, depois removido) ---
            Action<RegistryKey, string> processRunOnceEx = (baseKey, prefix) =>
            {
                try
                {
                    using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnceEx");
                    if (key == null) return;
                    foreach (var subKeyName in key.GetSubKeyNames())
                    {
                        using var subKey = key.OpenSubKey(subKeyName);
                        if (subKey == null) continue;
                        foreach (var valueName in subKey.GetValueNames())
                        {
                            if (!string.IsNullOrEmpty(valueName))
                            {
                                var cmd = subKey.GetValue(valueName)?.ToString() ?? "";
                                if (!string.IsNullOrEmpty(cmd))
                                {
                                    ExtractCommandParts(cmd, out string? exePath, out _);
                                    string k = MakeKey($"{subKeyName}_{valueName}", exePath ?? cmd);
                                    if (!apps.ContainsKey(k))
                                        apps[k] = new StartupAppDetails(valueName, cmd, $"{prefix}\\RunOnceEx\\{subKeyName}", StartupStatus.Enabled);
                                }
                            }
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            };
            processRunOnceEx(Registry.LocalMachine, "HKLM");
            processRunOnceEx(Registry.CurrentUser, "HKCU");

            // --- 7. ACTIVE SETUP (executado uma vez por usuário no logon) ---
            try
            {
                using var activeKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Active Setup\Installed Components");
                if (activeKey != null)
                {
                    foreach (var subName in activeKey.GetSubKeyNames())
                    {
                        try
                        {
                            if (subName.StartsWith("{", StringComparison.Ordinal)) continue; // skip CLSID GUIDs
                            using var compKey = activeKey.OpenSubKey(subName);
                            if (compKey == null) continue;
                            string stubPath = compKey.GetValue("StubPath") as string ?? "";
                            if (string.IsNullOrEmpty(stubPath)) continue;
                            ExtractCommandParts(stubPath, out string? exePath, out _);
                            string k = MakeKey($"ActiveSetup: {subName}", exePath ?? stubPath);
                            if (!apps.ContainsKey(k))
                            {
                                int version = compKey.GetValue("Version") as int? ?? 0;
                                var status = version > 0 ? StartupStatus.Enabled : StartupStatus.Disabled;
                                apps[k] = new StartupAppDetails($"ActiveSetup: {subName}", stubPath, @"HKLM\SOFTWARE\Microsoft\Active Setup\Installed Components", status);
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 8. ENTRADAS DESABILITADAS PELO KITLUGIA (backup em RemovedApps) ---
            // Ao desabilitar um item de Run, o SetStartupItemState (Acao A2) salva o comando
            // original em HKCU\Software\KitLugia\RemovedApps e DELETA o valor Run (apps que
            // ignoram o StartupApproved). Sem este bloco a entrada desaparecia da lista e nao
            // havia caminho de reabilitacao na UI - o backup ficava orfao no registro.
            // O item entra como Disabled com a Location reconstruida (hive + path) para o
            // SetStartupItemState(nome, true) cair no CASO 2 e restaurar o valor Run do backup.
            try
            {
                using var backupKey = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                if (backupKey != null)
                {
                    // Nomes ja visiveis na lista (com/sem sufixo) - evita linha duplicada
                    // quando o valor Run voltou a existir mas o backup antigo continua gravado.
                    var nomesExistentes = new HashSet<string>(
                        apps.Values.Select(a => a.Name.Replace(" [Desabilitado]", "").Trim()),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var valueName in backupKey.GetValueNames())
                    {
                        try
                        {
                            // Formato novo (SetStartupItemState): Nome__RunCommand/__RunHive/__RunPath/__RunValueName
                            if (valueName.EndsWith("__Command", StringComparison.Ordinal)
                                && valueName.Contains("__Run_", StringComparison.Ordinal))
                            {
                                int marker = valueName.LastIndexOf("__Run_", StringComparison.Ordinal);
                                string valName = valueName[..marker];
                                string prefix = valueName[..^"__Command".Length];
                                string command = backupKey.GetValue(valueName)?.ToString() ?? "";
                                if (string.IsNullOrWhiteSpace(valName) || string.IsNullOrWhiteSpace(command)) continue;
                                string hive = backupKey.GetValue(prefix + "__Hive")?.ToString() ?? "HKCU";
                                string path = backupKey.GetValue(prefix + "__Path")?.ToString() ?? @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
                                string originalValueName = backupKey.GetValue(prefix + "__ValueName")?.ToString() ?? valName;
                                RegistryValueKind valueKind = Enum.TryParse(backupKey.GetValue(prefix + "__Kind")?.ToString(), out RegistryValueKind parsedKind)
                                    ? parsedKind : RegistryValueKind.String;
                                // Um backup pode permanecer após uma restauração se o Windows
                                // negar apenas a limpeza do metadado. Não mostrar duplicata se a
                                // origem real já voltou a existir.
                                try
                                {
                                    RegistryKey sourceBase = hive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                                        ? Registry.LocalMachine : Registry.CurrentUser;
                                    using var sourceKey = sourceBase.OpenSubKey(path);
                                    if (sourceKey?.GetValue(originalValueName) != null) continue;
                                }
                                catch { }
                                ExtractCommandParts(command, out string? exePath, out _);
                                string k = MakeKey(originalValueName, $"{exePath}|{hive}|{path}");
                                if (apps.ContainsKey(k)) continue;
                                apps[k] = new StartupAppDetails($"{originalValueName} [Desabilitado]", command, $"{hive}\\{path}", StartupStatus.Disabled)
                                {
                                    StartupRegistryHive = hive,
                                    StartupRegistryPath = path,
                                    StartupRegistryValueName = originalValueName,
                                    StartupRegistryValueKind = valueKind
                                };
                                continue;
                            }

                            if (valueName.EndsWith("__RunCommand", StringComparison.Ordinal))
                            {
                                string appName = valueName.Substring(0, valueName.Length - "__RunCommand".Length);
                                if (string.IsNullOrWhiteSpace(appName) || nomesExistentes.Contains(appName)) continue;
                                string command = backupKey.GetValue(valueName)?.ToString() ?? "";
                                if (string.IsNullOrEmpty(command)) continue;

                                string hive = backupKey.GetValue(appName + "__RunHive")?.ToString() ?? "HKCU";
                                string path = backupKey.GetValue(appName + "__RunPath")?.ToString() ?? @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
                                string valName = backupKey.GetValue(appName + "__RunValueName")?.ToString() ?? appName;

                                ExtractCommandParts(command, out string? exePath, out _);
                                string k = MakeKey(valName, exePath);
                                if (apps.ContainsKey(k)) continue;
                                apps[k] = new StartupAppDetails($"{valName} [Desabilitado]", command, $"{hive}\\{path}", StartupStatus.Disabled)
                                {
                                    StartupRegistryHive = hive,
                                    StartupRegistryPath = path,
                                    StartupRegistryValueName = valName,
                                    StartupRegistryValueKind = RegistryValueKind.String
                                };
                                nomesExistentes.Add(valName);
                                continue;
                            }

                            // Formato antigo (BackupStartupItem): Nome__Command/__Location
                            if (valueName.EndsWith("__Command", StringComparison.Ordinal))
                            {
                                string appName = valueName.Substring(0, valueName.Length - "__Command".Length);
                                if (string.IsNullOrWhiteSpace(appName) || nomesExistentes.Contains(appName)) continue;
                                string command = backupKey.GetValue(valueName)?.ToString() ?? "";
                                if (string.IsNullOrEmpty(command)) continue;
                                string location = backupKey.GetValue(appName + "__Location")?.ToString() ?? "";

                                ExtractCommandParts(command, out string? exePath, out _);
                                string k = MakeKey(appName, exePath);
                                if (apps.ContainsKey(k)) continue;
                                var disabledApp = new StartupAppDetails($"{appName} [Desabilitado]", command, location, StartupStatus.Disabled);
                                string? savedTaskPath = backupKey.GetValue(GetBootTraySourceBackupValueName(appName, "TaskPath"))?.ToString();
                                ApplyRemovedTaskSourceMetadata(disabledApp, savedTaskPath);
                                apps[k] = disabledApp;
                                nomesExistentes.Add(appName);
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 9. LOCAIS DE PERSISTÊNCIA PROFUNDA (IFEO / LSA / Print Monitors) ---
            // Não aparecem no Gerenciador de Tarefas nem na aba Inicialização do Windows,
            // mas EXECUTAM no boot/logon. Era buraco de detecção vs Autoruns.
            if (!fast)
            {
                // 9a. IFEO Debugger: qualquer exe listado com valor "Debugger" é sequestrado
                // na inicialização (o Windows executa o Debugger no lugar do alvo).
                string[] ifeoRoots =
                {
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options"
                };
                foreach (var ifeoRoot in ifeoRoots)
                {
                    try
                    {
                        using var ifeoKey = Registry.LocalMachine.OpenSubKey(ifeoRoot);
                        if (ifeoKey == null) continue;
                        foreach (var subName in ifeoKey.GetSubKeyNames())
                        {
                            try
                            {
                                using var sub = ifeoKey.OpenSubKey(subName);
                                string? debugger = sub?.GetValue("Debugger") as string;
                                if (string.IsNullOrWhiteSpace(debugger)) continue;
                                ExtractCommandParts(debugger, out string? dbgExe, out _);
                                string k = MakeKey($"IFEO: {subName}", dbgExe ?? debugger);
                                if (apps.ContainsKey(k)) continue;
                                var ifeoItem = new StartupAppDetails($"IFEO: {subName}", debugger, $"HKLM\\{ifeoRoot}\\{subName}", StartupStatus.Enabled)
                                {
                                    Description = $"Sequestrador de execução: o Windows executa o Debugger no lugar de '{subName}' quando ele é iniciado. Legítimo em ferramentas de debug; estranho aqui = malware/persistência."
                                };
                                apps[k] = ifeoItem;
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }

                // 9b. LSA: DLLs carregadas pelo lsass no boot (Authentication/Notification/
                // Security Packages). Nativas do Windows são filtradas; DLL estranha aqui
                // é o clássico robo de credenciais/persistência.
                string[] lsaPaths =
                {
                    @"SYSTEM\CurrentControlSet\Control\Lsa",
                    @"SYSTEM\CurrentControlSet\Control\Lsa\OSConfig"
                };
                foreach (var lsaPath in lsaPaths)
                {
                    try
                    {
                        using var lsa = Registry.LocalMachine.OpenSubKey(lsaPath);
                        if (lsa == null) continue;
                        foreach (var valName in new[] { "Authentication Packages", "Notification Packages", "Security Packages" })
                        {
                            string raw = lsa.GetValue(valName) as string ?? "";
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            foreach (var dll in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                            {
                                // Pacotes nativos do Windows — não são persistência
                                if (dll.Equals("msv1_0", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("schannel", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("wdigest", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("kerberos", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("pku2u", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("negotiate", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("negotiateext", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("cloudap", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("tspkg", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("liveid", StringComparison.OrdinalIgnoreCase) ||
                                    dll.Equals("wlidsvc", StringComparison.OrdinalIgnoreCase)) continue;
                                string k = MakeKey($"LSA: {dll}", dll);
                                if (apps.ContainsKey(k)) continue;
                                apps[k] = new StartupAppDetails($"LSA: {dll}", dll, $"HKLM\\{lsaPath}", StartupStatus.Enabled)
                                {
                                    Description = "DLL carregada pelo lsass (autoridade de segurança) no boot. Pacotes desconhecidos aqui são o método clássico de roubo de credenciais/persistência."
                                };
                            }
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }

                // 9c. Print Monitors: DLL carregada pelo spooler no boot (spot clássico de
                // persistência). Monitores nativos do Windows são filtrados.
                try
                {
                    using var mon = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Monitors");
                    if (mon != null)
                    {
                        foreach (var subName in mon.GetSubKeyNames())
                        {
                            try
                            {
                                using var sub = mon.OpenSubKey(subName);
                                string driver = sub?.GetValue("Driver") as string ?? "";
                                if (string.IsNullOrWhiteSpace(driver)) continue;
                                if (driver.Equals("localspl.dll", StringComparison.OrdinalIgnoreCase) ||
                                    driver.Equals("usbmon.dll", StringComparison.OrdinalIgnoreCase) ||
                                    driver.Equals("wsdmon.dll", StringComparison.OrdinalIgnoreCase) ||
                                    driver.Equals("portpmon.dll", StringComparison.OrdinalIgnoreCase)) continue;

                                // Monitores nativos conhecidos pelo NOME da chave (o Driver varia entre builds)
                                bool isNativeMonitor =
                                    subName.Equals("Local Port", StringComparison.OrdinalIgnoreCase) ||
                                    subName.Equals("Standard TCP/IP Port", StringComparison.OrdinalIgnoreCase) ||
                                    subName.Equals("USB Monitor", StringComparison.OrdinalIgnoreCase) ||
                                    subName.Equals("WSD Port", StringComparison.OrdinalIgnoreCase) ||
                                    subName.Equals("Microsoft Shared Fax Monitor", StringComparison.OrdinalIgnoreCase) ||
                                    driver.Equals("tcpmon.dll", StringComparison.OrdinalIgnoreCase);

                                string k = MakeKey($"PrintMon: {subName}", driver);
                                if (apps.ContainsKey(k)) continue;
                                apps[k] = new StartupAppDetails($"PrintMon: {subName}", driver, @"HKLM\SYSTEM\CurrentControlSet\Control\Print\Monitors", StartupStatus.Enabled)
                                {
                                    Description = isNativeMonitor
                                        ? "Monitor de impressão nativo do Windows (carregado pelo spooler no boot). Seguro — não remova."
                                        : "Monitor de impressão de terceiros carregado pelo spooler no boot. Comum em impressoras virtuais/PDF; desconhecido = suspeito."
                                };
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // Uma mesma StartupTask UWP pode aparecer duas vezes: uma como origem nativa
            // (UWP Settings) e outra como item espelhado no Boot Tray. O espelho mantém
            // o comando/AUMID, mas não carrega os metadados do manifesto. Reaproveita o
            // logo e o executável da entrada nativa para que o item do Boot Tray não
            // caia no ícone genérico.
            if (!fast)
            {
                var uwpMetadata = apps.Values
                    .Where(a => (a.FullCommand ?? "").StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(a => a.FullCommand, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new
                    {
                        Command = g.Key,
                        Source = g.FirstOrDefault(a =>
                            !a.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase) &&
                            (!string.IsNullOrWhiteSpace(a.IconFilePath) || !string.IsNullOrWhiteSpace(a.FilePath)))
                    })
                    .Where(x => x.Source != null)
                    .ToDictionary(x => x.Command, x => x.Source!, StringComparer.OrdinalIgnoreCase);

                foreach (var app in apps.Values)
                {
                    string command = app.FullCommand ?? "";
                    if (!command.StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase) ||
                        !uwpMetadata.TryGetValue(command, out var source)) continue;

                    if (string.IsNullOrWhiteSpace(app.IconFilePath)) app.IconFilePath = source.IconFilePath;
                    if (string.IsNullOrWhiteSpace(app.FilePath)) app.FilePath = source.FilePath;
                    if (string.IsNullOrWhiteSpace(app.Publisher)) app.Publisher = source.Publisher;
                }
            }

            // Fabricante + caminho resolvido: só na varredura COMPLETA. A "fast" é a primeira
            // pintura da tela e não pode pagar uma leitura de FileVersionInfo por item.
            if (!fast) EnrichMetadata(apps.Values.ToList());

            return apps.Values.OrderBy(a => a.Name).ToList();
        }

        #endregion

        #region Gerenciamento de Estado (Habilitar/Desabilitar/Remover)

        public static (bool Success, string Message) SetStartupItemState(string appName, bool enable, bool silentMode = false)
        {
            // Limpa sufixo [Desabilitado] do nome
            appName = appName.Replace(" [Desabilitado]", "").Trim();
            var startupApp = FindAppByName(appName);
            if (startupApp == null) return (false, "App não encontrado.");
            return SetStartupItemState(startupApp, enable, silentMode);
        }

        /// <summary>Aplica a alteração sobre a entrada selecionada, sem resolver novamente por nome ambíguo.</summary>
        public static (bool Success, string Message) SetStartupItemState(StartupAppDetails startupApp, bool enable, bool silentMode = false)
        {
            if (startupApp == null) return (false, "App não encontrado.");
            string appName = (startupApp.Name ?? "").Replace(" [Desabilitado]", "").Trim();
            if (string.IsNullOrWhiteSpace(appName)) return (false, "Nome do aplicativo inválido.");

            // CASO 1: Tarefa do Agendador (KitLugia ou Externa)
            if (startupApp.Location.Contains("Agendador"))
            {
                try
                {
                    using (var ts = new TaskService())
                    {
                        Microsoft.Win32.TaskScheduler.Task? task = null;
                        if (!string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                        {
                            try { task = ts.GetTask(startupApp.StartupTaskPath); }
                            catch { Logger.LogWarning("StartupManager", $"Tarefa não encontrada pelo caminho exato: {startupApp.StartupTaskPath}"); }
                        }
                        if (task == null && string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                            task = ts.RootFolder.Tasks.FirstOrDefault(t =>
                                t.Name.Equals("KitLUGIA_Elevated_" + appName, StringComparison.OrdinalIgnoreCase)
                                || t.Name.Equals("KitLUGIA_Delayed_" + appName, StringComparison.OrdinalIgnoreCase)
                                || t.Name.Equals("KitLUGIA_NonAdmin_" + appName, StringComparison.OrdinalIgnoreCase));
                        if (task == null && string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                        {
                            // Tarefas externas podem repetir o mesmo nome em pastas diferentes.
                            // A localização armazenada na linha identifica a pasta original.
                            const string folderPrefix = "Agendador de Tarefas (";
                            if (startupApp.Location.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)
                                && startupApp.Location.EndsWith(")", StringComparison.Ordinal))
                            {
                                string folderPath = startupApp.Location.Substring(folderPrefix.Length,
                                    startupApp.Location.Length - folderPrefix.Length - 1);
                                try
                                {
                                    var exactFolder = ts.GetFolder(folderPath);
                                    task = exactFolder.Tasks.FirstOrDefault(t =>
                                        t.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
                                }
                                catch { Logger.LogWarning("StartupManager", $"Pasta de tarefa não encontrada: {folderPath}"); }
                            }
                        }
                        if (task == null && string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                        {
                            Microsoft.Win32.TaskScheduler.Task? FindTask(TaskFolder folder)
                            {
                                var found = folder.Tasks.FirstOrDefault(t =>
                                    t.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
                                if (found != null) return found;
                                foreach (var sf in folder.SubFolders)
                                {
                                    try
                                    {
                                        var r = FindTask(sf);
                                        if (r != null) return r;
                                    }
                                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                                }
                                return null;
                            }
                            task = FindTask(ts.RootFolder);
                        }

                        if (task != null)
                        {
                            task.Definition.Settings.Enabled = enable;
                            var parentFolder = task.Folder ?? ts.RootFolder;
                            parentFolder.RegisterTaskDefinition(task.Name, task.Definition,
                                TaskCreation.Update, null, null, task.Definition.Principal.LogonType);
                            var verifiedTask = ts.GetTask(task.Path);
                            if (verifiedTask == null || verifiedTask.Enabled != enable)
                                return (false, "O Agendador não confirmou o novo estado da tarefa.");

                            string actionMsg = enable ? "Habilitado" : "Desabilitado";
                            InvalidateCache();
                            return (true, silentMode ? "" : $"Item agendado '{appName}' foi {actionMsg}.");
                        }

                        // A remoção do Boot Tray mantém a definição original em backup, mas
                        // não restaura a inicialização automaticamente. Se o usuário habilitar
                        // depois a linha antiga do Agendador, recriamos a tarefa pelo XML salvo
                        // em seu caminho original em vez de falhar com "tarefa não encontrada".
                        if (enable && !string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                        {
                            string? savedTaskPath = null;
                            string? savedTaskXml = null;
                            try
                            {
                                using var sourceBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                                savedTaskPath = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "TaskPath"))?.ToString();
                                savedTaskXml = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "TaskXml"))?.ToString();
                            }
                            catch (Exception backupReadEx)
                            {
                                Logger.LogError("StartupManager.ReadRemovedTaskBackup " + appName, backupReadEx.Message);
                                return (false, "Não foi possível ler o backup da tarefa original; nenhum estado foi alterado.");
                            }

                            if (!string.IsNullOrWhiteSpace(savedTaskPath)
                                && !string.IsNullOrWhiteSpace(savedTaskXml)
                                && string.Equals(savedTaskPath, startupApp.StartupTaskPath, StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    string enabledXml = SetScheduledTaskXmlEnabled(savedTaskXml, true);
                                    string trimmedPath = savedTaskPath.TrimStart('\\');
                                    int lastSlash = trimmedPath.LastIndexOf('\\');
                                    string taskName = lastSlash >= 0 ? trimmedPath[(lastSlash + 1)..] : trimmedPath;
                                    string folderPath = lastSlash >= 0 ? "\\" + trimmedPath[..lastSlash] : "\\";
                                    var folder = ts.GetFolder(folderPath);
                                    folder.RegisterTask(taskName, enabledXml, TaskCreation.CreateOrUpdate,
                                        null, null, TaskLogonType.InteractiveToken);
                                    var restoredTask = ts.GetTask(savedTaskPath);
                                    if (restoredTask == null || !restoredTask.Enabled)
                                        throw new InvalidOperationException("O Agendador não confirmou a tarefa restaurada como habilitada.");

                                    ClearBootTraySourceBackup(appName);
                                    InvalidateCache();
                                    return (true, silentMode ? "" : $"'{appName}' habilitado; tarefa original restaurada em {savedTaskPath}.");
                                }
                                catch (Exception restoreEx)
                                {
                                    Logger.LogError("StartupManager.RestoreRemovedTask " + appName, restoreEx.Message);
                                    return (false, $"Não foi possível restaurar a tarefa original; o backup foi preservado: {restoreEx.Message}");
                                }
                            }
                        }
                    }
                    return (false, "Tarefa agendada não encontrada.");
                }
                catch (Exception ex)
                {
                    return (false, $"Erro ao alterar tarefa: {ex.Message}");
                }
            }

            // CASO 1-B: Turbo Boot (KitLugia)
            if (startupApp.Location.Contains("Turbo Boot"))
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey, true);
                    if (key != null)
                    {
                        if (enable)
                        {
                            // Re-enable: restore command from backup if available
                            string? command = key.GetValue(appName + "__Backup")?.ToString();
                            if (string.IsNullOrWhiteSpace(command))
                                return (false, "Comando original não encontrado em backup. Use 'Restaurar para Inicialização Padrão'.");

                            string adminBackup = key.GetValue(appName + "__AdminBackup")?.ToString() ?? "1";
                            bool runAsAdmin = adminBackup != "0";

                            // O modo sem administrador depende de uma tarefa auxiliar. Recriá-la
                            // antes de descartar o backup evita um item aparentemente habilitado,
                            // mas incapaz de iniciar no próximo boot.
                            if (!runAsAdmin)
                            {
                                ExtractCommandParts(command, out string? executable, out string? arguments);
                                if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
                                    return (false, $"Não foi possível resolver o executável salvo de '{appName}'. O backup foi preservado e o item continua desabilitado.");

                                if (!RegisterNonAdminTask(appName, executable, arguments))
                                    return (false, $"Não foi possível recriar a tarefa não-admin de '{appName}'. O backup foi preservado e o item continua desabilitado.");
                            }
                            else
                            {
                                // Remove eventual tarefa antiga caso o modo salvo seja Admin.
                                if (!UnregisterNonAdminTask(appName))
                                    return (false, $"Não foi possível remover a tarefa não-admin antiga de '{appName}'. O backup foi preservado.");
                            }

                            key.SetValue(appName, command, RegistryValueKind.String);
                            key.SetValue(appName + "__Admin", runAsAdmin ? "1" : "0", RegistryValueKind.String);
                            foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                            {
                                string backupName = appName + "__Source" + field + "Backup";
                                object? saved = key.GetValue(backupName);
                                if (saved != null) key.SetValue(appName + "__Source" + field, saved, key.GetValueKind(backupName));
                                key.DeleteValue(backupName, false);
                            }
                            key.DeleteValue(appName + "__Backup", false);
                            key.DeleteValue(appName + "__AdminBackup", false);
                            InvalidateCache();
                            return (true, $"'{appName}' reativado no Turbo Boot ({(runAsAdmin ? "Admin" : "sem Admin")}).");
                        }
                        else
                        {
                            // Disable: save command to backup then remove from startup list
                            string? command = key.GetValue(appName)?.ToString();
                            if (string.IsNullOrWhiteSpace(command))
                                return (false, "O comando original do Boot Tray não foi encontrado; nada foi removido.");
                            key.SetValue(appName + "__Backup", command);
                            string? adminFlag = key.GetValue(appName + "__Admin")?.ToString();
                            key.SetValue(appName + "__AdminBackup", adminFlag ?? "1");
                            foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                            {
                                string activeName = appName + "__Source" + field;
                                object? sourceValue = key.GetValue(activeName);
                                if (sourceValue != null) key.SetValue(appName + "__Source" + field + "Backup", sourceValue, key.GetValueKind(activeName));
                            }
                            // A tarefa auxiliar pertence somente a este aplicativo. Nunca tocar
                            // na tarefa principal \KitLugia, responsável por iniciar o próprio Tray.
                            if (!UnregisterNonAdminTask(appName))
                            {
                                key.DeleteValue(appName + "__Backup", false);
                                key.DeleteValue(appName + "__AdminBackup", false);
                                foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                                    key.DeleteValue(appName + "__Source" + field + "Backup", false);
                                return (false, $"Não foi possível remover a tarefa não-admin de '{appName}'. O item continua configurado no Boot Tray.");
                            }
                            key.DeleteValue(appName, false);
                            key.DeleteValue(appName + "__Admin", false);
                            foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                                key.DeleteValue(appName + "__Source" + field, false);
                            InvalidateCache();
                            return (true, $"'{appName}' desabilitado do Turbo Boot.");
                        }
                    }
                    return (false, "Chave KitLugia não encontrada.");
                }
                catch (Exception ex)
                {
                    return (false, $"Erro ao desabilitar Turbo Boot: {ex.Message}");
                }
            }

            // CASO 1-C: Persistência profunda (IFEO / LSA / PrintMon), UWP StartupTask e
            // Active Setup — locais que o toggle genérico (CASO 2) não sabe mexer e antes
            // fingiam sucesso (escreviam StartupApproved inútil e retornavam "Habilitado").
            string deepLoc = startupApp.Location ?? "";
            if (deepLoc.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) &&
                (appName.StartsWith("IFEO: ", StringComparison.OrdinalIgnoreCase) ||
                 appName.StartsWith("LSA: ", StringComparison.OrdinalIgnoreCase) ||
                 appName.StartsWith("PrintMon: ", StringComparison.OrdinalIgnoreCase)))
            {
                return ToggleDeepPersistenceItem(startupApp, appName, enable, silentMode);
            }

            if (deepLoc.StartsWith("UWP", StringComparison.OrdinalIgnoreCase) &&
                (startupApp.FullCommand ?? "").StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase))
            {
                return ToggleUwpStartupTask(startupApp, appName, enable, silentMode);
            }

            if (deepLoc.Contains("Active Setup\\Installed Components", StringComparison.OrdinalIgnoreCase) &&
                appName.StartsWith("ActiveSetup: ", StringComparison.OrdinalIgnoreCase))
            {
                return ToggleActiveSetupItem(startupApp, appName, enable, silentMode);
            }

            // CASO 2: Registro ou Pasta de Inicialização
            // Corrigido: detecta pastas de startup mesmo de labels WMI
            string loc = startupApp.Location ?? "";
            string? resolvedFolderPath = null;
            string? resolvedRegHive = null;
            string? resolvedRegPath = null;
            string? resolvedValueName = null;
            // Entrada do ramo de 32 bits: o StartupApproved dela vive em Run32/RunOnce32, não em
            // Run/RunOnce — misturar os dois fazia o Gerenciador de Tarefas discordar do KitLugia.
            bool resolvedIsWow64 = false;

            // Detecta pasta de inicialização (exclui AutorunsDisabled)
            if ((loc.Contains("\\Startup") || loc.Contains("\\Start Menu")) && !loc.Contains("AutorunsDisabled"))
                resolvedFolderPath = loc;
            else if (loc.StartsWith("Startup: Startup", StringComparison.OrdinalIgnoreCase) || loc.Equals("Startup", StringComparison.OrdinalIgnoreCase))
                resolvedFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);

            // Detecta registro (corrigido: WOW6432Node tem prefixo "HKLM\WOW6432Node\")
            if (loc.StartsWith("HKLM\\WOW6432Node", StringComparison.OrdinalIgnoreCase))
            {
                resolvedRegHive = "HKLM";
                resolvedRegPath = loc.Substring("HKLM\\WOW6432Node\\".Length);
                resolvedIsWow64 = true;
                resolvedValueName = appName;
            }
            else if (loc.StartsWith("HKCU") || loc.StartsWith("HKLM"))
            {
                resolvedRegHive = loc.StartsWith("HKLM") ? "HKLM" : "HKCU";
                int slashIdx = loc.IndexOf('\\');
                if (slashIdx > 0)
                    resolvedRegPath = loc.Substring(slashIdx + 1);
                // HKCU\Windows\Load e ...\Run: o NOME do valor é "Load"/"Run" (o appName é
                // o exe dentro do comando). Sem isto o toggle procurava/deletava um valor
                // com o nome errado e fingia sucesso.
                if (resolvedRegPath != null)
                {
                    if (resolvedRegPath.Equals("Windows\\Load", StringComparison.OrdinalIgnoreCase)) resolvedValueName = "Load";
                    else if (resolvedRegPath.Equals("Windows\\Run", StringComparison.OrdinalIgnoreCase)) resolvedValueName = "Run";
                }
                if (resolvedValueName == null)
                    resolvedValueName = appName;
            }

            // A identidade capturada durante a enumeração é mais precisa que reconstruir a
            // localização pelo texto da UI (especialmente WOW6432Node e nomes de valor distintos).
            if (!string.IsNullOrWhiteSpace(startupApp.StartupRegistryHive)
                && !string.IsNullOrWhiteSpace(startupApp.StartupRegistryPath)
                && !string.IsNullOrWhiteSpace(startupApp.StartupRegistryValueName))
            {
                resolvedRegHive = startupApp.StartupRegistryHive;
                resolvedRegPath = startupApp.StartupRegistryPath;
                resolvedValueName = startupApp.StartupRegistryValueName;
                resolvedIsWow64 = resolvedRegPath.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
            }

            // Detecta WMI que na verdade referencia pasta de startup
            if (loc.StartsWith("Startup:") && resolvedFolderPath == null)
            {
                string wmiLocation = loc.Replace("Startup:", "").Trim();
                if (wmiLocation.Equals("Startup", StringComparison.OrdinalIgnoreCase))
                    resolvedFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                else if (wmiLocation.StartsWith("HKU", StringComparison.OrdinalIgnoreCase) || wmiLocation.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase))
                {
                    var allApps = GetStartupAppsWithDetails(true);
                    var realEntry = allApps.FirstOrDefault(a =>
                        a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase) &&
                        !a.Location.StartsWith("Startup:"));
                    if (realEntry != null)
                    {
                        loc = realEntry.Location;
                        if (loc.Contains("\\Startup"))
                            resolvedFolderPath = loc;
                        else if (loc.StartsWith("HK"))
                        {
                            if (loc.StartsWith("HKLM\\WOW6432Node", StringComparison.OrdinalIgnoreCase))
                            {
                                resolvedRegHive = "HKLM";
                                resolvedRegPath = loc.Substring("HKLM\\WOW6432Node\\".Length);
                                resolvedIsWow64 = true;
                            }
                            else
                            {
                                resolvedRegHive = loc.StartsWith("HKLM") ? "HKLM" : "HKCU";
                                int slashIdx = loc.IndexOf('\\');
                                if (slashIdx > 0) resolvedRegPath = loc.Substring(slashIdx + 1);
                            }
                            resolvedValueName = appName;
                        }
                    }
                }
            }

            // --- EXECUTA A AÇÃO COM SUPORTE A MÚLTIPLOS MECANISMOS ---
            bool anyActionTaken = false;
            List<string> actionsTaken = new();

            // --- AÇÃO ESPECIAL: RESTAURAR DE AutorunsDisabled ---
            if (enable && loc.Contains("AutorunsDisabled"))
            {
                try
                {
                    // A origem pode ser a pasta comum (todos os usuários). Restaurar sempre
                    // para a pasta pessoal movia atalhos para o perfil errado.
                    string disabledFolder = loc;
                    if (!Directory.Exists(disabledFolder))
                        disabledFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AutorunsDisabled");
                    string startupFolder = Directory.GetParent(disabledFolder)?.FullName
                        ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                    if (Directory.Exists(disabledFolder))
                    {
                        foreach (var file in Directory.GetFiles(disabledFolder, appName + ".*"))
                        {
                            string dest = Path.Combine(startupFolder, Path.GetFileName(file));
                            if (!File.Exists(dest)) File.Move(file, dest);
                            else File.Delete(file);
                            anyActionTaken = true;
                            actionsTaken.Add($"Restaurado de AutorunsDisabled: {Path.GetFileName(file)}");
                        }
                        foreach (var file in Directory.GetFiles(disabledFolder))
                        {
                            if (Path.GetFileNameWithoutExtension(file).Equals(appName, StringComparison.OrdinalIgnoreCase))
                            {
                                string dest = Path.Combine(startupFolder, Path.GetFileName(file));
                                if (!File.Exists(dest)) File.Move(file, dest);
                                else File.Delete(file);
                                anyActionTaken = true;
                                actionsTaken.Add($"Restaurado de AutorunsDisabled: {Path.GetFileName(file)}");
                            }
                        }
                    }
                    // Atualiza localização para a pasta de startup correta
                    resolvedFolderPath = startupFolder;
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // Ação A: Desabilitar via StartupApproved (RUN)
            if (resolvedRegHive != null)
            {
                try
                {
                    RegistryKey baseKey = resolvedRegHive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                    // PORTADO DO optimizerDuck: a subchave depende do tipo de chave lida
                    // (Run/RunOnce/Run32/RunOnce32). Antes tudo caía em StartupApproved\Run —
                    // desabilitar um item de RunOnce (ou de WOW6432Node) gravava o flag no blob
                    // errado e o Windows continuava executando o item.
                    bool isRunOnceKey = resolvedRegPath != null &&
                        (resolvedRegPath.Contains("Once", StringComparison.OrdinalIgnoreCase) ||
                         resolvedIsWow64 && resolvedRegPath.Contains("RunOnce", StringComparison.OrdinalIgnoreCase));
                    string approvedRegPath = $"{StartupApprovedRoot}\\{ApprovedSubKeyLeaf(resolvedRegPath ?? "Run", resolvedIsWow64, isRunOnceKey)}";
                    // 12 bytes (flag + FILETIME): é o formato que o Gerenciador de Tarefas entende,
                    // incluindo a data da alteração mostrada naquela tela.
                    byte[] valueToSet = BuildApprovedData(enable);

                    using (var key = baseKey.OpenSubKey(approvedRegPath, true) ?? baseKey.CreateSubKey(approvedRegPath))
                    {
                        key.SetValue(resolvedValueName, valueToSet, RegistryValueKind.Binary);
                        actionsTaken.Add($"StartupApproved[{resolvedValueName}]");
                    }
                    anyActionTaken = true;

                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                // Ação A2: Salvar valor Run e deletá-lo ao desabilitar (apps como Vencord/Vesktop ignoram StartupApproved)
                if (!enable && resolvedRegPath != null && !string.IsNullOrEmpty(resolvedValueName))
                {
                    try
                    {
                        RegistryKey baseKey = resolvedRegHive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                        using var runKey = baseKey.OpenSubKey(resolvedRegPath, writable: true);
                        if (runKey != null)
                        {
                            string? originalValue = runKey.GetValue(resolvedValueName)?.ToString();
                            if (originalValue != null)
                            {
                                // O backup é indexado pela identidade completa, não só pelo nome:
                                // HKCU\Run\App e HKLM\Run\App podem coexistir sem colidir.
                                using var backupKey = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                                if (backupKey == null) throw new IOException("Não foi possível criar o backup da entrada Run.");
                                RegistryValueKind originalKind = runKey.GetValueKind(resolvedValueName);
                                string backupPrefix = GetRunBackupPrefix(resolvedValueName, resolvedRegHive, resolvedRegPath);
                                backupKey.SetValue(backupPrefix + "__Command", originalValue, RegistryValueKind.String);
                                backupKey.SetValue(backupPrefix + "__Hive", resolvedRegHive, RegistryValueKind.String);
                                backupKey.SetValue(backupPrefix + "__Path", resolvedRegPath, RegistryValueKind.String);
                                backupKey.SetValue(backupPrefix + "__ValueName", resolvedValueName, RegistryValueKind.String);
                                backupKey.SetValue(backupPrefix + "__Kind", originalKind.ToString(), RegistryValueKind.String);
                                backupKey.SetValue(backupPrefix + "__Timestamp", DateTime.Now.ToString("O"), RegistryValueKind.String);

                                try { runKey.DeleteValue(resolvedValueName, throwOnMissingValue: false); }
                                catch
                                {
                                    foreach (string suffix in new[] { "__Command", "__Hive", "__Path", "__ValueName", "__Kind", "__Timestamp" })
                                        backupKey.DeleteValue(backupPrefix + suffix, false);
                                    throw;
                                }
                                actionsTaken.Add($"Run value salvo e removido: {resolvedRegHive}\\{resolvedRegPath}\\{resolvedValueName}");
                                anyActionTaken = true;
                            }
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
                else if (enable && resolvedRegPath != null && !string.IsNullOrEmpty(resolvedValueName))
                {
                    // Restaura o valor Run do backup ao reabilitar
                    bool restoredFromBackup = false;
                    try
                    {
                        // writable: a limpeza dos valores de backup no fim precisa de escrita. Sem
                        // isto o DeleteValue lancava UnauthorizedAccessException (engolida pelo
                        // catch) e o backup ficava no registro para sempre - a entrada nunca saia
                        // da lista "[Desabilitado]" apos reabilitar (bug achado no teste 04/10).
                        using var backupKey = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                        if (backupKey != null)
                        {
                            string backupPrefix = GetRunBackupPrefix(resolvedValueName, resolvedRegHive ?? "HKCU", resolvedRegPath);
                            bool usesIdentityBackup = backupKey.GetValue(backupPrefix + "__Command") != null;
                            string legacyPrefix = appName;
                            string? savedCommand = backupKey.GetValue(usesIdentityBackup ? backupPrefix + "__Command" : legacyPrefix + "__RunCommand")?.ToString();
                            string? savedHive = backupKey.GetValue(usesIdentityBackup ? backupPrefix + "__Hive" : legacyPrefix + "__RunHive")?.ToString();
                            string? savedPath = backupKey.GetValue(usesIdentityBackup ? backupPrefix + "__Path" : legacyPrefix + "__RunPath")?.ToString();
                            string? savedValueName = backupKey.GetValue(usesIdentityBackup ? backupPrefix + "__ValueName" : legacyPrefix + "__RunValueName")?.ToString();
                            string? savedKindText = usesIdentityBackup ? backupKey.GetValue(backupPrefix + "__Kind")?.ToString() : null;
                            if (!string.IsNullOrEmpty(savedCommand) && !string.IsNullOrEmpty(savedHive) && !string.IsNullOrEmpty(savedPath) && !string.IsNullOrEmpty(savedValueName))
                            {
                                RegistryKey restoreBase = savedHive == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                                using var restoreKey = restoreBase.OpenSubKey(savedPath, writable: true) ?? restoreBase.CreateSubKey(savedPath);
                                if (restoreKey == null) throw new IOException($"Não foi possível abrir/criar {savedHive}\\{savedPath}.");
                                RegistryValueKind savedKind = Enum.TryParse(savedKindText, out RegistryValueKind parsedKind)
                                    ? parsedKind : startupApp.StartupRegistryValueKind ?? RegistryValueKind.String;
                                restoreKey.SetValue(savedValueName, savedCommand, savedKind);
                                actionsTaken.Add($"Run value restaurado do backup: {savedHive}\\{savedPath}\\{savedValueName}");
                                anyActionTaken = true;

                                // Remove os valores de backup após restaurar
                                if (usesIdentityBackup)
                                {
                                    foreach (string suffix in new[] { "__Command", "__Hive", "__Path", "__ValueName", "__Kind", "__Timestamp" })
                                        backupKey.DeleteValue(backupPrefix + suffix, false);
                                }
                                else
                                {
                                    backupKey.DeleteValue(appName + "__RunCommand", false);
                                    backupKey.DeleteValue(appName + "__RunHive", false);
                                    backupKey.DeleteValue(appName + "__RunPath", false);
                                    backupKey.DeleteValue(appName + "__RunValueName", false);
                                }
                                restoredFromBackup = true;
                            }
                        }
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                    // Fallback: formato ANTIGO do backup (BackupStartupItem: __Command/__Location).
                    // RestoreRemovedItem sabe restaurar esses (valor Run ou pasta de Startup) e
                    // limpa as chaves; sem isto, entradas gravadas no formato antigo nao
                    // reabilitavam pela lista (o item aparecia mas o clique nao fazia nada).
                    if (!restoredFromBackup)
                    {
                        string locBackup = startupApp.Location ?? "";
                        bool restauravel = locBackup.StartsWith("HK", StringComparison.OrdinalIgnoreCase)
                                        || locBackup.Contains("\\Startup", StringComparison.OrdinalIgnoreCase)
                                        || locBackup.Contains("\\Start Menu", StringComparison.OrdinalIgnoreCase);
                        if (restauravel)
                        {
                            try
                            {
                                var legado = RestoreRemovedItem(appName);
                                if (legado.Success) actionsTaken.Add("Run value restaurado do backup legado");
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    }
                }
            }

            // Ação B: Desabilitar via StartupApproved (StartupFolder)
            if (resolvedFolderPath != null)
            {
                try
                {
                    string approvedRegPath = $"{StartupApprovedRoot}\\StartupFolder";
                    string commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup).TrimEnd('\\');
                    string folderForHive = (resolvedFolderPath ?? "").TrimEnd('\\');
                    RegistryKey approvedBaseKey = folderForHive.Equals(commonStartup, StringComparison.OrdinalIgnoreCase)
                        || folderForHive.StartsWith(commonStartup + "\\", StringComparison.OrdinalIgnoreCase)
                        ? Registry.LocalMachine
                        : Registry.CurrentUser;
                    // 12 bytes com FILETIME, igual ao Gerenciador de Tarefas (ver BuildApprovedData).
                    byte[] valueToSet = BuildApprovedData(enable);

                    // Search for the correct entry name in StartupApproved
                    using (var approvedKey = approvedBaseKey.OpenSubKey(approvedRegPath, true) ?? approvedBaseKey.CreateSubKey(approvedRegPath))
                    {
                        bool found = false;
                        string fc = startupApp.FullCommand ?? "";
                        string[] lnkNames = {
                            appName + ".lnk",
                            appName + ".ink",
                            Path.GetFileName(fc.Trim('"')),
                            GetFileNameFromCommandLine(fc)
                        };

                        foreach (var lnkName in lnkNames)
                        {
                            if (!string.IsNullOrEmpty(lnkName) && approvedKey.GetValue(lnkName) != null)
                            {
                                approvedKey.SetValue(lnkName, valueToSet, RegistryValueKind.Binary);
                                actionsTaken.Add($"StartupApproved\\StartupFolder[{lnkName}]");
                                found = true;
                                break;
                            }
                        }

                        if (!found)
                        {
                            // Create the entry anyway with the .lnk extension
                            approvedKey.SetValue(appName + ".lnk", valueToSet, RegistryValueKind.Binary);
                            actionsTaken.Add($"StartupApproved\\StartupFolder[{appName}.lnk] (created)");
                        }
                    }

                    // If disabling, also move the .lnk to AutorunsDisabled as a safety measure
                    if (!enable)
                    {
                        try
                        {
                            string startupFolder = resolvedFolderPath ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                            if (!Directory.Exists(startupFolder)) startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);

                            string disabledDir = Path.Combine(startupFolder, "AutorunsDisabled");
                            if (!Directory.Exists(disabledDir)) Directory.CreateDirectory(disabledDir);

                            foreach (var pattern in new[] { $"{appName}.lnk", $"{appName}.ink", $"{appName}.url" })
                            {
                                string srcPath = Path.Combine(startupFolder, pattern);
                                if (File.Exists(srcPath))
                                {
                                    string destPath = Path.Combine(disabledDir, pattern);
                                    if (!File.Exists(destPath)) File.Move(srcPath, destPath);
                                    else File.Delete(srcPath);
                                    actionsTaken.Add($"Move to AutorunsDisabled: {pattern}");
                                }
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }

                    anyActionTaken = true;
                }
                catch (Exception ex)
                {
                    return (false, $"Erro na pasta de inicialização: {ex.Message}");
                }
            }

            // Ação D: Para WMI-only items sem localização resolvida (fallback para Task Scheduler)
            if (!anyActionTaken)
            {
                try
                {
                    string cmdLine = startupApp.FullCommand ?? "";
                    ExtractCommandParts(cmdLine, out string? exePath, out string? exeArgs);
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        string taskName = $"KitLUGIA_Fallback_{SanitizeTaskName(appName)}";
                        if (!enable)
                        {
                            using (var ts = new TaskService())
                            {
                                var existing = ts.RootFolder.Tasks.FirstOrDefault(t => t.Name == taskName);
                                if (existing != null)
                                {
                                    ts.RootFolder.DeleteTask(taskName);
                                    actionsTaken.Add("Tarefa fallback removida");
                                }
                            }
                        }
                        else
                        {
                            using (var ts = new TaskService())
                            {
                                var td = ts.NewTask();
                                td.RegistrationInfo.Description = $"KitLugia fallback para {appName}";
                                td.Principal.LogonType = TaskLogonType.InteractiveToken;
                                td.Actions.Add(new ExecAction(exePath, exeArgs, null));
                                td.Triggers.Add(new LogonTrigger());
                                td.Settings.Enabled = true;
                                td.Settings.StartWhenAvailable = true;
                                td.Settings.AllowHardTerminate = true;
                                ts.RootFolder.RegisterTaskDefinition(taskName, td,
                                    TaskCreation.CreateOrUpdate, null, null, TaskLogonType.InteractiveToken);
                                actionsTaken.Add("Tarefa fallback criada");
                            }
                        }
                        anyActionTaken = true;
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // Ação E: Se mesmo assim não funcionou, varredura completa de backup
            if (!anyActionTaken && !enable)
            {
                try
                {
                    // Brute-force: scan all Run/RunOnce for any value containing this name
                    BruteForceDisableStartup(appName);
                    actionsTaken.Add("Varredura completa (brute-force)");
                    anyActionTaken = true;
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            if (!anyActionTaken)
                return (false, "Não foi possível encontrar o mecanismo de inicialização deste app.");

            InvalidateCache();
            string actionsSummary = string.Join("; ", actionsTaken);
            return (true, silentMode ? "" : $"'{appName}' {(enable ? "Habilitado" : "Desabilitado")}. [{actionsSummary}]");
        }

        /// <summary>
        /// Liga/desliga itens de persistência profunda (IFEO / LSA / PrintMon) de forma
        /// REVERSÍVEL: o valor original vai para HKCU\Software\KitLugia\RemovedApps
        /// (mesma chave de backup do resto do toggle) e a reabilitação o restaura.
        /// </summary>
        private static (bool Success, string Message) ToggleDeepPersistenceItem(StartupAppDetails app, string appName, bool enable, bool silentMode)
        {
            string loc = app.Location ?? "";
            try
            {
                // ---- IFEO: Debugger do alvo ----
                if (loc.Contains("\\Image File Execution Options\\", StringComparison.OrdinalIgnoreCase))
                {
                    string target = appName.Substring("IFEO: ".Length);
                    string keyPath = (loc.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase)
                        ? @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\"
                        : @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\") + target;
                    using var key = Registry.LocalMachine.OpenSubKey(keyPath, writable: true);
                    if (key == null) return (false, $"Chave IFEO de '{target}' não encontrada.");

                    if (!enable)
                    {
                        string? dbg = key.GetValue("Debugger") as string;
                        if (dbg == null) return (false, "Entrada IFEO já está sem Debugger.");
                        using var bk = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                        bk.SetValue(appName + "__IfeoDebugger", dbg);
                        key.DeleteValue("Debugger", false);
                        InvalidateCache();
                        return (true, silentMode ? "" : $"IFEO '{target}' desabilitado (Debugger removido — reversível).");
                    }
                    else
                    {
                        string? saved = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey)?.GetValue(appName + "__IfeoDebugger") as string;
                        if (string.IsNullOrEmpty(saved)) return (false, "Nenhum backup do Debugger para restaurar.");
                        key.SetValue("Debugger", saved, RegistryValueKind.String);
                        using var bk = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                        bk?.DeleteValue(appName + "__IfeoDebugger", false);
                        InvalidateCache();
                        return (true, silentMode ? "" : $"IFEO '{target}' habilitado (Debugger restaurado).");
                    }
                }

                // ---- LSA: remove/restaura a DLL da lista (Authentication/Notification/Security Packages) ----
                if (loc.Contains("\\Control\\Lsa", StringComparison.OrdinalIgnoreCase))
                {
                    string dll = appName.Substring("LSA: ".Length);
                    string lsaPath = loc.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ? loc.Substring(5) : loc.TrimStart('\\');
                    using var key = Registry.LocalMachine.OpenSubKey(lsaPath, writable: true);
                    if (key == null) return (false, "Chave LSA não encontrada.");

                    foreach (var valName in new[] { "Authentication Packages", "Notification Packages", "Security Packages" })
                    {
                        string raw = key.GetValue(valName) as string ?? "";
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        var parts = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
                        if (!parts.Remove(dll)) continue;

                        if (!enable)
                        {
                            using var bk = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                            bk.SetValue(appName + "__LsaValue", valName);
                            bk.SetValue(appName + "__LsaRaw", raw);
                            key.SetValue(valName, string.Join(",", parts));
                            InvalidateCache();
                            return (true, silentMode ? "" : $"LSA '{dll}' removido de {valName} (reversível). Reinicie o Windows para aplicar.");
                        }
                        else
                        {
                            string? savedRaw = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey)?.GetValue(appName + "__LsaRaw") as string;
                            string? savedVal = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey)?.GetValue(appName + "__LsaValue") as string;
                            if (!string.IsNullOrEmpty(savedRaw) && !string.IsNullOrEmpty(savedVal))
                            {
                                key.SetValue(savedVal, savedRaw, RegistryValueKind.String);
                                using var bk = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                                bk?.DeleteValue(appName + "__LsaRaw", false);
                                bk?.DeleteValue(appName + "__LsaValue", false);
                            }
                            else
                            {
                                // Sem backup: reinsere no fim da lista atual
                                string cur = key.GetValue(valName) as string ?? "";
                                key.SetValue(valName, string.IsNullOrWhiteSpace(cur) ? dll : cur.TrimEnd(',') + "," + dll);
                            }
                            InvalidateCache();
                            return (true, silentMode ? "" : $"LSA '{dll}' restaurado. Reinicie o Windows para aplicar.");
                        }
                    }
                    return (false, $"DLL '{dll}' não encontrada nos pacotes LSA.");
                }

                // ---- PrintMon: Driver do monitor ----
                if (loc.Contains("\\Control\\Print\\Monitors", StringComparison.OrdinalIgnoreCase))
                {
                    string monName = appName.Substring("PrintMon: ".Length);
                    using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Monitors\" + monName, writable: true);
                    if (key == null) return (false, $"Monitor '{monName}' não encontrado.");

                    if (!enable)
                    {
                        string? drv = key.GetValue("Driver") as string;
                        if (drv == null) return (false, "Monitor já está sem Driver.");
                        using var bk = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                        bk.SetValue(appName + "__PrintMonDriver", drv);
                        key.DeleteValue("Driver", false);
                        InvalidateCache();
                        return (true, silentMode ? "" : $"Monitor '{monName}' desabilitado (reversível). Reinicie o spooler/Windows para aplicar.");
                    }
                    else
                    {
                        string? saved = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey)?.GetValue(appName + "__PrintMonDriver") as string;
                        if (string.IsNullOrEmpty(saved)) return (false, "Nenhum backup do Driver para restaurar.");
                        key.SetValue("Driver", saved, RegistryValueKind.String);
                        using var bk = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                        bk?.DeleteValue(appName + "__PrintMonDriver", false);
                        InvalidateCache();
                        return (true, silentMode ? "" : $"Monitor '{monName}' habilitado (Driver restaurado).");
                    }
                }

                return (false, "Local de persistência não reconhecido.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao alterar persistência: {ex.Message}");
            }
        }

        /// <summary>
        /// Liga/desliga tarefas de inicialização UWP/MSIX pelo mesmo registro que o
        /// Gerenciador de Tarefas usa (antes: fallback criava tarefa agendada fake).
        /// Fontes: AppModel SystemAppData (Family!TaskId, State 2=on/1=off pelo usuário)
        /// e Explorer\StartupTasks (AUMID, State 1=on/0=off).
        /// </summary>
        private static (bool Success, string Message) ToggleUwpStartupTask(StartupAppDetails app, string appName, bool enable, bool silentMode)
        {
            try
            {
                string aumid = (app.FullCommand ?? "").Substring("StartupTask: ".Length).Trim();
                if (string.IsNullOrEmpty(aumid)) return (false, "Identificador UWP vazio.");

                if (aumid.Contains('!'))
                {
                    // AppModel SystemAppData: HKCU\...\SystemAppData\<Family>\<TaskId>
                    int bang = aumid.IndexOf('!');
                    string family = aumid[..bang];
                    string taskId = aumid[(bang + 1)..];
                    string path = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{family}\{taskId}";
                    using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
                    if (key == null) return (false, $"Tarefa UWP '{aumid}' não encontrada no registro.");
                    key.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);
                    InvalidateCache();
                    return (true, silentMode ? "" : $"'{appName}' {(enable ? "habilitado" : "desabilitado")} (igual ao Gerenciador de Tarefas).");
                }
                else
                {
                    // Explorer\StartupTasks: HKCU (por usuário) ou HKLM (global — loc diz)
                    string leaf = aumid.TrimStart('\\');
                    if (app.Location?.Contains("(Global)", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        using var key = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks\" + leaf, writable: true);
                        if (key == null) return (false, $"Tarefa UWP '{leaf}' não encontrada (HKLM).");
                        key.SetValue("State", enable ? 1 : 0, RegistryValueKind.DWord);
                    }
                    else
                    {
                        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks\" + leaf, writable: true);
                        if (key == null) return (false, $"Tarefa UWP '{leaf}' não encontrada (HKCU).");
                        key.SetValue("State", enable ? 1 : 0, RegistryValueKind.DWord);
                    }
                    InvalidateCache();
                    return (true, silentMode ? "" : $"'{appName}' {(enable ? "habilitado" : "desabilitado")}.");
                }
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao alterar tarefa UWP: {ex.Message}");
            }
        }

        /// <summary>
        /// Liga/desliga componentes do Active Setup (StubPath) de forma reversível:
        /// desabilitar = salva o StubPath no backup e deleta o valor; habilitar = restaura.
        /// </summary>
        private static (bool Success, string Message) ToggleActiveSetupItem(StartupAppDetails app, string appName, bool enable, bool silentMode)
        {
            try
            {
                string subName = appName.Substring("ActiveSetup: ".Length);
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Active Setup\Installed Components\" + subName, writable: true);
                if (key == null) return (false, $"Componente '{subName}' não encontrado.");

                if (!enable)
                {
                    string? stub = key.GetValue("StubPath") as string;
                    if (stub == null) return (false, "Componente já está sem StubPath.");
                    using var bk = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                    bk.SetValue(appName + "__ActiveSetupStub", stub);
                    key.DeleteValue("StubPath", false);
                    InvalidateCache();
                    return (true, silentMode ? "" : $"'{subName}' desabilitado (StubPath removido — reversível).");
                }
                else
                {
                    string? saved = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey)?.GetValue(appName + "__ActiveSetupStub") as string;
                    if (string.IsNullOrEmpty(saved)) return (false, "Nenhum backup do StubPath para restaurar.");
                    key.SetValue("StubPath", saved, RegistryValueKind.String);
                    using var bk = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                    bk?.DeleteValue(appName + "__ActiveSetupStub", false);
                    InvalidateCache();
                    return (true, silentMode ? "" : $"'{subName}' habilitado (StubPath restaurado).");
                }
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao alterar Active Setup: {ex.Message}");
            }
        }

        private static void BruteForceDisableStartup(string appName)
        {
            // NOTE: Registry Run values are NOT deleted — StartupApproved handles the disabled state
            // so the app stays visible in the list

            // Scan Startup folder for any file matching the name
            string[] startupFolders = {
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)
            };

            foreach (var folder in startupFolders)
            {
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    foreach (var file in Directory.GetFiles(folder))
                    {
                        string fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.Equals(appName, StringComparison.OrdinalIgnoreCase))
                        {
                            string disabledDir = Path.Combine(folder, "AutorunsDisabled");
                            if (!Directory.Exists(disabledDir)) Directory.CreateDirectory(disabledDir);
                            string dest = Path.Combine(disabledDir, Path.GetFileName(file));
                            if (!File.Exists(dest)) File.Move(file, dest);
                            else File.Delete(file);
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            // Write StartupApproved\Run as disabled
            try
            {
                byte[] disabledValue = { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                using var runApproved = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true)
                    ?? Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run");
                runApproved?.SetValue(appName, disabledValue, RegistryValueKind.Binary);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // Write StartupApproved\StartupFolder as disabled
            try
            {
                byte[] disabledValue = { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
                using var folderApproved = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", true)
                    ?? Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder");
                folderApproved?.SetValue(appName + ".lnk", disabledValue, RegistryValueKind.Binary);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        public static (bool Success, string Message) RemoveStartupItem(string appName)
        {
            appName = appName.Replace(" [Desabilitado]", "").Trim();
            var startupApp = FindAppByName(appName);
            if (startupApp == null) return (false, "Aplicativo não encontrado na lista.");
            return RemoveStartupItem(startupApp);
        }

        /// <summary>Remove exatamente a linha selecionada, sem resolver por nome ambíguo.</summary>
        public static (bool Success, string Message) RemoveStartupItem(StartupAppDetails startupApp)
        {
            if (startupApp == null) return (false, "Aplicativo não encontrado na lista.");
            string appName = (startupApp.Name ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(appName)) return (false, "Nome do aplicativo inválido.");

            // Itens do KitBoot têm backup e tarefa auxiliar próprios. Não permitir que o botão
            // genérico de remoção tente tratá-los como Run/atalho do Windows.
            if (startupApp.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase))
                return (false, "Este item pertence ao KitLugia Boot Tray. Use 'Remover do KitLugia Boot Tray' ou 'Restaurar para Inicialização Padrão' para preservar a integridade dos backups e tarefas.");

            // Backup before removal
            BackupStartupItem(startupApp);

            try
            {
                if (startupApp.Location.Contains("Agendador"))
                {
                    using (var ts = new TaskService())
                    {
                        // Tarefas de aplicativos do KitLugia: correspondência exata para não
                        // confundir, por exemplo, "App" com "App Helper".
                        Microsoft.Win32.TaskScheduler.Task? task = null;
                        if (!string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                        {
                            try { task = ts.GetTask(startupApp.StartupTaskPath); }
                            catch { Logger.LogWarning("StartupManager", $"Tarefa não encontrada pelo caminho exato: {startupApp.StartupTaskPath}"); }
                        }
                        if (task == null && string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                            task = ts.RootFolder.Tasks.FirstOrDefault(t =>
                                t.Name.Equals("KitLUGIA_Elevated_" + appName, StringComparison.OrdinalIgnoreCase)
                                || t.Name.Equals("KitLUGIA_Delayed_" + appName, StringComparison.OrdinalIgnoreCase)
                                || t.Name.Equals("KitLUGIA_NonAdmin_" + appName, StringComparison.OrdinalIgnoreCase));
                        if (task != null)
                        {
                            string exactTaskPath = task.Path;
                            (task.Folder ?? ts.RootFolder).DeleteTask(task.Name);
                            if (ts.GetTask(exactTaskPath) != null)
                                return (false, $"O Agendador ainda informa que a tarefa '{exactTaskPath}' existe.");
                            InvalidateCache();
                            return (true, $"Tarefa '{appName}' removida do agendador.");
                        }

                        // External task — recursive search by exact name
                        Microsoft.Win32.TaskScheduler.Task? FindTask(TaskFolder folder)
                        {
                            var found = folder.Tasks.FirstOrDefault(t =>
                                t.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
                            if (found != null) return found;
                            foreach (var sf in folder.SubFolders)
                            {
                                try
                                {
                                    var r = FindTask(sf);
                                    if (r != null) return r;
                                }
                                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                            }
                            return null;
                        }
                        var extTask = string.IsNullOrWhiteSpace(startupApp.StartupTaskPath) ? FindTask(ts.RootFolder) : null;
                        if (extTask != null)
                        {
                            string exactTaskPath = extTask.Path;
                            (extTask.Folder ?? ts.RootFolder).DeleteTask(extTask.Name);
                            if (ts.GetTask(exactTaskPath) != null)
                                return (false, $"O Agendador ainda informa que a tarefa '{exactTaskPath}' existe.");
                            InvalidateCache();
                            return (true, $"Tarefa '{appName}' removida do agendador.");
                        }

                        return (false, "Tarefa agendada não encontrada.");
                    }
                }
                else if (startupApp.Location.Contains("\\Startup") || startupApp.Location.Contains("\\Start Menu"))
                {
                    // Tenta múltiplas extensões de atalho
                    string[] extensions = { ".lnk", ".ink", ".url", ".pif", ".exe", ".bat", ".cmd", ".ps1" };
                    bool deleted = false;
                    foreach (var ext in extensions)
                    {
                        string fullPath = Path.Combine(startupApp.Location, appName + ext);
                        if (File.Exists(fullPath))
                        {
                            File.Delete(fullPath);
                            deleted = true;
                        }
                    }
                    if (deleted)
                    {
                        InvalidateCache();
                        CleanStartupApprovedForFolder(startupApp);
                        return (true, $"Atalho/arquivo '{appName}' deletado permanentemente.");
                    }

                    // Fallback: busca por nome sem extensão
                    var looseFile = Directory.GetFiles(startupApp.Location, $"{appName}.*").FirstOrDefault();
                    if (looseFile != null)
                    {
                        File.Delete(looseFile);
                        InvalidateCache();
                        CleanStartupApprovedForFolder(startupApp);
                        return (true, $"Arquivo '{Path.GetFileName(looseFile)}' deletado permanentemente.");
                    }
                }
                else if (startupApp.Location.StartsWith("HK"))
                {
                    RegistryKey baseKey = startupApp.Location.StartsWith("HKLM") ? Registry.LocalMachine : Registry.CurrentUser;
                    string subKeyPath;
                    if (startupApp.Location.StartsWith("HKLM\\WOW6432Node", StringComparison.OrdinalIgnoreCase))
                        subKeyPath = startupApp.Location.Substring("HKLM\\WOW6432Node\\".Length);
                    else
                        subKeyPath = startupApp.Location.Substring(startupApp.Location.IndexOf('\\') + 1);

                    string registryValueName = startupApp.StartupRegistryValueName ?? appName;
                    if (startupApp.StartupRegistryPath is { Length: > 0 } exactPath)
                        subKeyPath = exactPath;
                    if (startupApp.StartupRegistryHive?.Equals("HKLM", StringComparison.OrdinalIgnoreCase) == true)
                        baseKey = Registry.LocalMachine;
                    using (var key = baseKey.OpenSubKey(subKeyPath, true))
                    {
                        if (key != null && key.GetValue(registryValueName) != null)
                        {
                            key.DeleteValue(registryValueName);
                            InvalidateCache();
                            CleanStartupApprovedForRegistry(startupApp, registryValueName, subKeyPath, baseKey);
                            return (true, $"Entrada de registro '{appName}' removida.");
                        }
                    }
                }

                // CASO 3: UWP — desabilita via registro + remove tarefa fallback
                if (startupApp.Location.Contains("UWP"))
                {
                    string fullCmd = startupApp.FullCommand ?? "";
                    var match = System.Text.RegularExpressions.Regex.Match(fullCmd, @"^StartupTask:\s+(.+)$");
                    if (match.Success)
                    {
                        string id = match.Groups[1].Value;
                        string? pkgFamily = null;
                        string? taskId = null;
                        if (id.Contains("!"))
                        {
                            int idx = id.IndexOf('!');
                            pkgFamily = id.Substring(0, idx);
                            taskId = id.Substring(idx + 1);
                        }

                        // Desabilita via AppModel
                        if (pkgFamily != null && taskId != null)
                        {
                            string appModelPath = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{pkgFamily}\{taskId}";
                            using (var taskKey = Registry.CurrentUser.OpenSubKey(appModelPath, true))
                            {
                                if (taskKey?.GetValue("State") != null)
                                    taskKey.SetValue("State", 0, RegistryValueKind.DWord);
                            }
                        }

                        // Remove tarefa fallback KitLugia
                        try
                        {
                            using (var ts = new TaskService())
                            {
                                string taskName = $"KitLUGIA_UWP_{SanitizeTaskName(startupApp.Name ?? appName)}";
                                var existing = ts.RootFolder.Tasks.FirstOrDefault(t => t.Name == taskName);
                                if (existing != null)
                                    ts.RootFolder.DeleteTask(taskName);
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                        InvalidateCache();
                        return (true, $"App UWP '{appName}' desabilitado permanentemente.");
                    }
                }

                return (false, "Não foi possível localizar o item físico para remoção.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao remover item: {ex.Message}");
            }
        }

        #endregion

        #region Gerenciamento de Tarefas (Elevadas/Atrasadas)

        public static List<StartupAppDetails> GetExternalTaskSchedulerApps()
        {
            var apps = new List<StartupAppDetails>();
            try
            {
                using (var ts = new TaskService())
                {
                    Action<TaskFolder> scanFolder = null!;
                    scanFolder = (folder) =>
                    {
                        foreach (var task in folder.Tasks)
                        {
                            if (task.Name.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase)) continue;
                            // Tarefas internas do Windows vivem sob esta árvore. Filtrar pelo nome
                            // escondia entradas legítimas como OneDrive e Microsoft Edge Update.
                            if (folder.Path.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase)
                                || folder.Path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase)) continue;

                            bool hasStartupTrigger = task.Definition.Triggers.Any(t =>
                                t is LogonTrigger || t is BootTrigger || t is SessionStateChangeTrigger);

                            if (!hasStartupTrigger) continue;

                            string fullCommand = "";
                            if (task.Definition.Actions.OfType<ExecAction>().FirstOrDefault() is ExecAction action)
                            {
                                fullCommand = FullCommandFromExecAction(action);
                            }

                            StartupManager.ExtractCommandParts(fullCommand, out string? exePath, out _);
                            if (string.IsNullOrEmpty(exePath)) continue;
                            string name = task.Name;
                            string location = folder.Path == "\\" ? "Agendador de Tarefas" : $"Agendador de Tarefas ({folder.Path})";
                            bool isElevated = task.Definition.Principal.RunLevel == TaskRunLevel.Highest;
                            var status = task.Enabled ? (isElevated ? StartupStatus.Elevated : StartupStatus.Enabled) : StartupStatus.Disabled;
                            apps.Add(new StartupAppDetails(name, fullCommand, location, status)
                            {
                                RunsElevated = isElevated,
                                StartupTaskPath = task.Path
                            });
                        }

                        foreach (var subFolder in folder.SubFolders)
                        {
                            try { scanFolder(subFolder); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    };

                    scanFolder(ts.RootFolder);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return apps.OrderBy(a => a.Name).ToList();
        }

        public static List<StartupAppDetails> GetUWPStartupApps()
        {
            var apps = new List<StartupAppDetails>();

            // --- Task Scheduler subfolders com AppUserModelId ---
            try
            {
                using (var ts = new TaskService())
                {
                    Action<TaskFolder> scanUwpFolder = null!;
                    scanUwpFolder = (folder) =>
                    {
                        foreach (var task in folder.Tasks)
                        {
                            try
                            {
                                bool hasUserTrigger = task.Definition.Triggers.Any(t =>
                                    t is LogonTrigger || t is SessionStateChangeTrigger);
                                if (!hasUserTrigger) continue;

                                string? appId = null;
                                string? exePath = null;
                                string args = "";

                                if (task.Definition.Actions.OfType<ExecAction>().FirstOrDefault() is ExecAction execAction)
                                {
                                    exePath = execAction.Path;
                                    args = execAction.Arguments ?? "";
                                    var match = System.Text.RegularExpressions.Regex.Match(args,
                                        @"-AppId\s+([^\s]+)");
                                    if (match.Success)
                                        appId = match.Groups[1].Value;
                                }

                                if (string.IsNullOrEmpty(appId)) continue;

                                string fullCmd = !string.IsNullOrEmpty(exePath)
                                    ? $"\"{exePath}\" {args}".Trim()
                                    : args;
                                string loc = folder.Path == "\\" ? "UWP Store App" : $"UWP ({folder.Path})";

                                apps.Add(new StartupAppDetails(appId, fullCmd, loc, task.Enabled ? StartupStatus.Enabled : StartupStatus.Disabled));
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }

                        foreach (var sf in folder.SubFolders)
                        {
                            try { scanUwpFolder(sf); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    };

                    scanUwpFolder(ts.RootFolder);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 3. UWP StartupTask API registries (o que o Task Manager mostra) ---
            // Windows 10/11 armazena o estado das tarefas de inicialização UWP em:
            // HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks\{AUMID}
            AddUWPStartupTasksFromRegistry(Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks",
                "UWP (Windows Settings)", apps);

            // --- 4. Machine-wide UWP StartupTasks ---
            AddUWPStartupTasksFromRegistry(Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks",
                "UWP (Global)", apps);

            // --- 5. AppModel SystemAppData (fonte primária de estado para tarefas UWP) ---
            // Windows 10/11 também armazena o estado em:
            // HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{PackageFamilyName}\{TaskId}
            // State: 0=Disabled, 1=DisabledByUser, 2=Enabled, 3=DisabledByPolicy
            try
            {
                string appModelPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
                using var appModelKey = Registry.CurrentUser.OpenSubKey(appModelPath);
                if (appModelKey != null)
                {
                    foreach (var pkgFamilyName in appModelKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var pkgKey = appModelKey.OpenSubKey(pkgFamilyName);
                            if (pkgKey == null) continue;

                            foreach (var taskId in pkgKey.GetSubKeyNames())
                            {
                                try
                                {
                                    using var taskKey = pkgKey.OpenSubKey(taskId);
                                    if (taskKey == null) continue;

                                    var stateObj = taskKey.GetValue("State");
                                    if (stateObj == null) continue;

                                    int state = Convert.ToInt32(stateObj);

                                    // Filtra valores não-StarupTask (caso outros dados coincidam em SystemAppData)
                                    if (state < 0 || state > 3) continue;

                                    bool isEnabled = state == 2;
                                    string displayName = ResolvePackageFamilyName(pkgFamilyName);

                                    // Evita duplicatas se já veio do Explorer\StartupTasks
                                    string key = MakeKey(displayName, $"StartupTask: {pkgFamilyName}!{taskId}");
                                    if (apps.Any(a =>
                                        a.Name.Equals(displayName, StringComparison.OrdinalIgnoreCase) &&
                                        a.FullCommand != null &&
                                        a.FullCommand.IndexOf(pkgFamilyName, StringComparison.OrdinalIgnoreCase) >= 0))
                                        continue;

                                    apps.Add(new StartupAppDetails(
                                        displayName,
                                        $"StartupTask: {pkgFamilyName}!{taskId}",
                                        "UWP (Settings)",
                                        isEnabled ? StartupStatus.Enabled : StartupStatus.Disabled));
                                }
                                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // --- 6. PACOTES COM StartupTask NO MANIFEST (AppxManifest.xml) ---
            // PORTADO DO optimizerDuck (Domain/...: ScanUwpStartupTasks): nem todo app da Loja que
            // inicia com o Windows aparece em Explorer\StartupTasks ou SystemAppData antes de ser
            // aberto pela primeira vez — o AppxManifest.xml do pacote é a fonte que sobra. O KitLugia
            // não cobria esses itens; agora lista tudo o que o Gerenciador de Tarefas lista.
            try
            {
                AddUwpStartupTasksFromManifests(apps);
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return apps.OrderBy(a => a.Name).ToList();
        }

        /// <summary>Repertório per-user de pacotes instalados (chave que o PackageManager usa).</summary>
        private const string PackageRepositoryRoot =
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        /// <summary>Raiz do estado per-user das tarefas de inicialização de pacotes.</summary>
        private const string SystemAppDataRoot =
            @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

        /// <summary>
        /// Varre o repositório de pacotes do usuário; para cada AppxManifest.xml que declara
        /// StartupTask, adiciona a entrada com o estado real (SystemAppData State; sem estado,
        /// o atributo Enabled do manifesto). Itens já conhecidos (mesmo FamilyName!TaskId) são
        /// ignorados — o item 5 já os listou.
        /// </summary>
        private static void AddUwpStartupTasksFromManifests(List<StartupAppDetails> apps)
        {
            using var repository = Registry.CurrentUser.OpenSubKey(PackageRepositoryRoot);
            if (repository == null) return;

            foreach (var packageKeyName in repository.GetSubKeyNames())
            {
                try
                {
                    using var packageKey = repository.OpenSubKey(packageKeyName);
                    if (packageKey?.GetValue("PackageRootFolder") is not string installPath) continue;

                    string manifestPath = Path.Combine(installPath, "AppxManifest.xml");
                    if (!File.Exists(manifestPath)) continue;

                    // Substring antes do XML: a esmagadora maioria dos pacotes não declara
                    // StartupTask e não vale a pena montar um XDocument para cada um.
                    string manifestText = File.ReadAllText(manifestPath);
                    if (!manifestText.Contains("StartupTask", StringComparison.Ordinal)) continue;

                    var manifest = XDocument.Parse(manifestText);
                    var startupTasks = manifest
                        .Descendants()
                        .Where(e => e.Name.LocalName == "StartupTask")
                        .ToList();
                    if (startupTasks.Count == 0) continue;

                    string familyName = PackageFamilyName(
                        packageKey.GetValue("PackageID") as string ?? packageKeyName) ?? "";
                    if (familyName.Length == 0) continue;

                    // Nome que o shell mostra (resolve ms-resource:... que o manifesto cria).
                    string? shellName = ResolveShellDisplayName(familyName);
                    string displayName = !string.IsNullOrWhiteSpace(shellName)
                        ? shellName!
                        : ResolvePackageFamilyName(familyName);

                    // Editor do pacote (Identity/Publisher vem como CN=...)
                    string? publisher = null;
                    var identityEl = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity");
                    string? publisherRaw = (string?)identityEl?.Attribute("Publisher");
                    if (!string.IsNullOrWhiteSpace(publisherRaw))
                    {
                        publisher = publisherRaw.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)
                            ? publisherRaw.Substring(3)
                            : publisherRaw;
                    }

                    // Executável real do pacote (para o ícone da lista).
                    string? exePath = null;
                    try
                    {
                        string? exe = (string?)manifest
                            .Descendants()
                            .FirstOrDefault(e => e.Name.LocalName == "Application")
                            ?.Attribute("Executable");
                        if (!string.IsNullOrWhiteSpace(exe))
                            exePath = Path.IsPathRooted(exe) ? exe : Path.Combine(installPath, exe);
                    }
                    catch { }

                    // Logo do pacote: quando o exe não dá ícone (ou está em WindowsApps, com ACL
                    // restrita), o PNG declarado no manifesto é o ícone "de verdade" do app.
                    string? logoPath = ResolveUwpLogoFile(installPath, manifest);

                    foreach (var task in startupTasks)
                    {
                        string? taskId = (string?)task.Attribute("TaskId");
                        if (string.IsNullOrWhiteSpace(taskId)) continue;

                        string token = $"{familyName}!{taskId}";

                        // Já existe um item com este mesmo FamilyName!TaskId (veio da varredura do
                        // SystemAppData, que não abre o manifesto e por isso não sabe o ícone):
                        // completa o que falta nele em vez de duplicar a linha.
                        var existente = apps.FirstOrDefault(a =>
                            a.FullCommand != null &&
                            a.FullCommand.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (existente != null)
                        {
                            if (string.IsNullOrWhiteSpace(existente.IconFilePath))
                                existente.IconFilePath = logoPath
                                    ?? (exePath != null && File.Exists(exePath) ? exePath : "");
                            if (string.IsNullOrWhiteSpace(existente.FilePath) && exePath != null && File.Exists(exePath))
                                existente.FilePath = exePath;
                            if (string.IsNullOrWhiteSpace(existente.Publisher) && !string.IsNullOrWhiteSpace(publisher))
                                existente.Publisher = publisher!;
                            continue;
                        }

                        // Estado real: SystemAppData State (0=Disabled,1=DisabledByUser,2=Enabled,
                        // 4=EnabledByPolicy); sem estado ainda, vale o Enabled declarado no manifesto.
                        bool isEnabled = string.Equals(
                            (string?)task.Attribute("Enabled"), "true", StringComparison.OrdinalIgnoreCase);
                        try
                        {
                            using var stateKey = Registry.CurrentUser.OpenSubKey($"{SystemAppDataRoot}\\{familyName}\\{taskId}");
                            if (stateKey?.GetValue("State") is int state)
                                isEnabled = state is 2 or 4;
                        }
                        catch { }

                        string name = displayName;
                        if (startupTasks.Count > 1) name = $"{name} ({taskId})";

                        apps.Add(new StartupAppDetails(
                            name,
                            $"StartupTask: {familyName}!{taskId}",
                            "UWP (Settings)",
                            isEnabled ? StartupStatus.Enabled : StartupStatus.Disabled)
                        {
                            Publisher = publisher ?? "",
                            FilePath = exePath != null && File.Exists(exePath) ? exePath : "",
                            // A logo do manifesto vem primeiro: o exe em WindowsApps costuma dar
                            // ícone genérico (ou nada) por causa da ACL da pasta.
                            IconFilePath = logoPath ?? (exePath != null && File.Exists(exePath) ? exePath : "")
                        });
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }
        }

        /// <summary>
        /// Acha o PNG de logo de um pacote UWP no disco. O manifesto declara o nome "base"
        /// (Assets\Square44x44Logo.png), mas o arquivo real na pasta tem qualificador de escala
        /// (Square44x44Logo.scale-200.png, .targetsize-44_altform-unplated.png...), por isso testa
        /// os nomes mais comuns em ordem do maior para o menor. Testar arquivo por arquivo também
        /// contorna a ACL do WindowsApps, que proíbe LISTAR a pasta mas permite ler o arquivo.
        /// </summary>
        private static string? ResolveUwpLogoFile(string installPath, XDocument manifest)
        {
            try
            {
                string? logo =
                    (string?)manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements")?.Attribute("Square44x44Logo")
                    ?? (string?)manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements")?.Attribute("Square150x150Logo")
                    ?? (string?)manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Properties")?.Attribute("Logo");

                if (string.IsNullOrWhiteSpace(logo)) return null;

                string rel = logo.Replace('/', '\\');
                string pasta = Path.Combine(installPath, Path.GetDirectoryName(rel) ?? "");
                string baseNome = Path.GetFileNameWithoutExtension(rel);

                // Nome base as-is primeiro (pacotes que já embutem o qualificador no manifesto)
                string direto = Path.Combine(installPath, rel);
                if (File.Exists(direto)) return direto;

                foreach (var escala in new[] { "scale-400", "scale-200", "scale-150", "scale-125", "scale-100" })
                {
                    string c = Path.Combine(pasta, $"{baseNome}.{escala}.png");
                    if (File.Exists(c)) return c;
                }

                foreach (var tam in new[] { "targetsize-256", "targetsize-64", "targetsize-48", "targetsize-44", "targetsize-32" })
                {
                    string c = Path.Combine(pasta, $"{baseNome}.{tam}.png");
                    if (File.Exists(c)) return c;
                }
            }
            catch { Logger.LogWarning("StartupManager", "Falha ao achar logo do pacote UWP"); }

            return null;
        }

        /// <summary>
        /// Extrai o nome da família de um package full name
        /// (Name_Version_Arquitetura_ResourceId_PublisherId): nome de pacote não carrega underline,
        /// então o primeiro segmento + o último formam o family name.
        /// </summary>
        internal static string? PackageFamilyName(string packageFullName)
        {
            var segments = packageFullName.Split('_');
            if (segments.Length < 2) return null;

            string name = segments[0];
            string publisherId = segments[segments.Length - 1];
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(publisherId)) return null;

            return $"{name}_{publisherId}";
        }

        /// <summary>
        /// Nome exibido pelo shell para um app da Loja (shell:AppsFolder\FamilyName). Resolve as
        /// strings ms-resource: que o manifesto deixa — é o nome que o Gerenciador de Tarefas mostra.
        /// </summary>
        private static string? ResolveShellDisplayName(string familyName)
        {
            try
            {
                const uint SIGDN_NORMALDISPLAY = 0;
                var shellItemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");

                if (SHCreateItemFromParsingName($"shell:AppsFolder\\{familyName}", IntPtr.Zero, shellItemId, out var item) != 0 || item == null)
                    return null;

                try
                {
                    item.GetDisplayName(SIGDN_NORMALDISPLAY, out IntPtr namePtr);
                    if (namePtr == IntPtr.Zero) return null;
                    try
                    {
                        string? name = System.Runtime.InteropServices.Marshal.PtrToStringUni(namePtr);
                        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                    }
                    finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(namePtr); }
                }
                finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(item); }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return null;
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            string pszPath,
            IntPtr pbc,
            in Guid riid,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out IShellItem ppv);

        [System.Runtime.InteropServices.ComImport]
        [System.Runtime.InteropServices.Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            // ORDEM DA VTABLE DO IShellItem (não reordenar!): GetDisplayName é o 3º slot.
            // Declarar só GetDisplayName faria a chamada cair em BindToHandler e devolver lixo.
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        private static string ResolveAumidToDisplayName(string aumid)
        {
            // Tenta resolver via Windows PackageManager
            try
            {
                int exclamationIdx = aumid.IndexOf('!');
                if (exclamationIdx < 0) return aumid;

                string familyName = aumid.Substring(0, exclamationIdx);

                var pm = new Windows.Management.Deployment.PackageManager();
                var packages = pm.FindPackagesForUser(null, familyName);
                foreach (var pkg in packages)
                {
                    string? dn = pkg.DisplayName;
                    if (!string.IsNullOrEmpty(dn))
                        return dn;
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // Fallback: limpa o AUMID para algo legível
            try
            {
                // Remove sufixo _8wekyb3d8bbwe e parte após !
                string cleaned = aumid;
                int underscoreIdx = cleaned.LastIndexOf('_');
                if (underscoreIdx > 0 && cleaned.Length - underscoreIdx <= 20)
                    cleaned = cleaned.Substring(0, underscoreIdx);

                int exclamationIdx = cleaned.IndexOf('!');
                if (exclamationIdx > 0)
                    cleaned = cleaned.Substring(0, exclamationIdx);

                // Remove prefixo de publisher se parecer GUID
                cleaned = cleaned.Replace("_", " ").Replace(".", " ").Trim();
                // Remove partes numéricas hex curtas
                var parts = cleaned.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && parts[0].Length == 8 && parts[0].All(c => Uri.IsHexDigit(c)))
                    cleaned = string.Join(" ", parts.Skip(1));

                return cleaned.Length > 3 ? cleaned : aumid;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return aumid; }
        }

        private static string ResolvePackageFamilyName(string familyName)
        {
            try
            {
                var pm = new Windows.Management.Deployment.PackageManager();
                var packages = pm.FindPackagesForUser(null, familyName);
                foreach (var pkg in packages)
                {
                    string? dn = pkg.DisplayName;
                    if (!string.IsNullOrEmpty(dn))
                        return dn;
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            // Fallback: limpa o family name
            try
            {
                string cleaned = familyName;
                int underscoreIdx = cleaned.LastIndexOf('_');
                if (underscoreIdx > 0 && cleaned.Length - underscoreIdx <= 20)
                    cleaned = cleaned.Substring(0, underscoreIdx);

                cleaned = cleaned.Replace("_", " ").Replace(".", " ").Trim();
                var parts = cleaned.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && parts[0].Length == 8 && parts[0].All(c => Uri.IsHexDigit(c)))
                    cleaned = string.Join(" ", parts.Skip(1));

                return cleaned.Length > 3 ? cleaned : familyName;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return familyName; }
        }

        // --- Resolução de apps empacotados (UWP/MSIX) para o "Abrir Local do Arquivo" ---
        // Cache por Package Family Name -> localizações de instalação unidas por '|' (a primeira não-neutral
        // fica à frente: a pasta _neutral_ só guarda recursos/manifest, o payload real fica na de arquitetura).
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> PackagedAppInstallCache = new();
        private const int PackageQueryTimeoutMs = 20000;

        /// <summary>
        /// Todas as pastas de instalação (InstallLocation) de um pacote pelo Package Family Name.
        /// Ordenadas com a pasta de arquitetura (payload real) à frente da _neutral_. Vazia se não instalado.
        /// </summary>
        private static List<string> GetAllPackagedAppInstallLocations(string packageFamilyName)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(packageFamilyName)) return list;

            if (!PackagedAppInstallCache.TryGetValue(packageFamilyName, out string? joined))
            {
                joined = null;
                try
                {
                    string pkg = packageFamilyName.Replace("'", "''");
                    string cmd = $"$p = Get-AppxPackage -PackageTypeFilter All | Where-Object {{ $_.PackageFamilyName -eq '{pkg}' }}; if ($p) {{ $p.InstallLocation -join '|' }}";

                    // ProcessRunner drena stdout/stderr em paralelo e aplica timeout
                    // também ao processo filho. ReadToEnd sequencial aqui podia bloquear
                    // antes de WaitForExit se PowerShell enchesse o pipe de stderr.
                    var (exitCode, outText, errText) = ProcessRunner.Run(
                        "powershell.exe",
                        $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{cmd}\"",
                        PackageQueryTimeoutMs);
                    if (exitCode == 0)
                    {
                        joined = outText.Trim();
                        if (string.IsNullOrWhiteSpace(joined)) joined = null;
                    }
                    else
                    {
                        Logger.LogWarning("GetAllPackagedAppInstallLocations",
                            $"PowerShell terminou com código {exitCode}: {(string.IsNullOrWhiteSpace(errText) ? outText : errText)}");
                    }
                }
                catch { Logger.LogWarning("Unknown", "GetAllPackagedAppInstallLocations failed"); }

                PackagedAppInstallCache[packageFamilyName] = joined;
            }

            if (string.IsNullOrWhiteSpace(joined)) return list;
            foreach (string raw in joined.Split('|'))
            {
                string loc = raw.Trim();
                if (!string.IsNullOrEmpty(loc) && System.IO.Directory.Exists(loc)) list.Add(loc);
            }
            // Pastas de arquitetura (x64/arm64/x86) têm o payload real — vêm antes da _neutral_
            list.Sort((a, b) =>
                (a.Contains("_neutral_", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
              - (b.Contains("_neutral_", StringComparison.OrdinalIgnoreCase) ? 1 : 0));
            return list;
        }

        /// <summary>
        /// Melhor pasta de instalação do pacote (a de arquitetura, que contém os arquivos reais).
        /// Retorna null se o pacote não estiver instalado.
        /// </summary>
        public static string? GetPackagedAppInstallLocation(string packageFamilyName)
        {
            var all = GetAllPackagedAppInstallLocations(packageFamilyName);
            return all.Count > 0 ? all[0] : null;
        }

        /// <summary>
        /// Resolve o executável real de um app empacotado (UWP/MSIX/FullTrust) a partir do InstallLocation
        /// e do identificador da tarefa (ou Id da Application no manifest). Lê o AppxManifest.xml do pacote.
        /// Retorna o caminho completo do .exe, ou null se não for possível resolver.
        /// </summary>
        public static string? ResolvePackagedAppExecutable(string packageFamilyName, string taskOrAppId)
        {
            if (string.IsNullOrWhiteSpace(taskOrAppId)) return null;
            string targetId = taskOrAppId.Trim();

            // O payload pode estar em qualquer pasta do pacote (x64, neutral, arm64...) — varre todas
            foreach (string installLocation in GetAllPackagedAppInstallLocations(packageFamilyName))
            {
                string manifestPath = Path.Combine(installLocation, "AppxManifest.xml");
                if (!File.Exists(manifestPath)) continue;

                try
                {
                    var doc = XDocument.Load(manifestPath);
                    if (doc.Root == null) continue;

                    // 1) Acha a Application que contém um StartupTask com TaskId == targetId e pega seu Executable
                    foreach (var app in doc.Root.Descendants().Where(d => d.Name.LocalName == "Application"))
                    {
                        var task = app.Descendants().FirstOrDefault(d => d.Name.LocalName == "StartupTask");
                        if (task == null) continue;

                        var taskIdAttr = task.Attribute("TaskId");
                        if (taskIdAttr != null && string.Equals(taskIdAttr.Value.Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                        {
                            var exe = BuildLocalExePath(app, installLocation);
                            if (exe != null) return exe;
                        }
                    }

                    // 2) Fallback: Application cujo Id == targetId
                    foreach (var app in doc.Root.Descendants().Where(d => d.Name.LocalName == "Application"))
                    {
                        var idAttr = app.Attribute("Id");
                        if (idAttr == null) continue;
                        if (!string.Equals(idAttr.Value.Trim(), targetId, StringComparison.OrdinalIgnoreCase)) continue;

                        var exe = BuildLocalExePath(app, installLocation);
                        if (exe != null) return exe;
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return null;
        }

        private static string? BuildLocalExePath(XElement app, string installLocation)
        {
            try
            {
                var execAttr = app.Attribute("Executable");
                if (execAttr == null || string.IsNullOrWhiteSpace(execAttr.Value)) return null;

                string rel = execAttr.Value.Replace('/', '\\').TrimStart('\\');
                if (string.IsNullOrEmpty(rel)) return null;

                string full = Path.GetFullPath(Path.Combine(installLocation, rel));
                if (File.Exists(full)) return full;
                return null;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return null; }
        }

        private static void AddUWPStartupTasksFromRegistry(RegistryKey hive, string subKeyPath, string location, List<StartupAppDetails> apps)
        {
            try
            {
                using var tasksKey = hive.OpenSubKey(subKeyPath);                if (tasksKey == null) return;

                foreach (var subKeyName in tasksKey.GetSubKeyNames())
                {
                    try
                    {
                        using var entryKey = tasksKey.OpenSubKey(subKeyName);
                        if (entryKey == null) continue;

                        var stateObj = entryKey.GetValue("State");
                        if (stateObj == null) continue;

                        int state = Convert.ToInt32(stateObj);
                        // State: 0=Disabled, 1=Enabled, 2=EnabledByPolicy (Explorer\StartupTasks)
                        bool isEnabled = state >= 1;

                        string aumid = subKeyName;
                        string displayName = ResolveAumidToDisplayName(aumid);

                        // Evita duplicatas por nome parecido
                        if (apps.Any(a =>
                            a.Name.Equals(displayName, StringComparison.OrdinalIgnoreCase) &&
                            (a.Location ?? "").Contains("UWP", StringComparison.OrdinalIgnoreCase)))
                            continue;

                        apps.Add(new StartupAppDetails(
                            displayName,
                            $"StartupTask: {aumid}",
                            location,
                            isEnabled ? StartupStatus.Enabled : StartupStatus.Disabled));
                    }
                    catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        private static (bool Success, string Message) CreateUWPFallbackTask(string appName, string aumid, bool enable, bool silentMode)
        {
            if (!enable)
            {
                // Remove a tarefa fallback se existir
                try
                {
                    using (var ts = new TaskService())
                    {
                        string taskName = $"KitLUGIA_UWP_{SanitizeTaskName(appName)}";
                        var existing = ts.RootFolder.Tasks.FirstOrDefault(t => t.Name == taskName);
                        if (existing != null)
                        {
                            ts.RootFolder.DeleteTask(taskName);
                            InvalidateCache();
                            return (true, silentMode ? "" : $"Tarefa fallback '{appName}' foi removida.");
                        }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                return (true, silentMode ? "" : $"App UWP '{appName}' desabilitado (sem tarefa fallback).");
            }

            try
            {
                using (var ts = new TaskService())
                {
                    string taskName = $"KitLUGIA_UWP_{SanitizeTaskName(appName)}";
                    var td = ts.NewTask();
                    td.RegistrationInfo.Description = $"KitLugia fallback para {appName}";
                    td.Principal.LogonType = TaskLogonType.InteractiveToken;

                    // Launch via explorer shell:appsFolder
                    td.Actions.Add(new ExecAction("explorer.exe", $"shell:appsFolder\\{aumid}", null));

                    td.Triggers.Add(new LogonTrigger());
                    td.Settings.Enabled = true;
                    td.Settings.StartWhenAvailable = true;
                    td.Settings.AllowHardTerminate = true;

                    ts.RootFolder.RegisterTaskDefinition(taskName, td,
                        TaskCreation.CreateOrUpdate, null, null, TaskLogonType.InteractiveToken);

                    InvalidateCache();
                    return (true, silentMode ? "" : $"Tarefa fallback '{appName}' foi criada no agendador.");
                }
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao criar tarefa fallback para UWP: {ex.Message}");
            }
        }

        private static string SanitizeTaskName(string name)
        {
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
            {
                sb.Append(invalid.Contains(c) ? '_' : c);
            }
            // Trunca para evitar nomes muito longos no Task Scheduler
            return sb.Length > 80 ? sb.ToString(0, 80) : sb.ToString();
        }

        // --- AS 4 OPÇÕES DE CRIAÇÃO ---

        public static (bool Success, string Message) CreateDelayedStartupTask(string appName, string appPath, string? arguments)
        {
            return CreateTaskInternal(appName, appPath, arguments, elevated: false, forceLongDelay: false, sourceApp: null);
        }

        public static (bool Success, string Message) CreateDelayedStartupTask(StartupAppDetails sourceApp, string appPath, string? arguments)
            => CreateTaskInternal(sourceApp.Name, appPath, arguments, elevated: false, forceLongDelay: false, sourceApp);

        public static (bool Success, string Message) CreateElevatedStartupTask(string appName, string appPath, string? arguments)
        {
            return CreateTaskInternal(appName, appPath, arguments, elevated: true, forceLongDelay: false, sourceApp: null);
        }

        public static (bool Success, string Message) CreateElevatedStartupTask(StartupAppDetails sourceApp, string appPath, string? arguments)
            => CreateTaskInternal(sourceApp.Name, appPath, arguments, elevated: true, forceLongDelay: false, sourceApp);

        public static (bool Success, string Message) CreateElevatedDelayedStartupTask(string appName, string appPath, string? arguments)
        {
            return CreateTaskInternal(appName, appPath, arguments, elevated: true, forceLongDelay: true, sourceApp: null);
        }

        public static (bool Success, string Message) CreateElevatedDelayedStartupTask(StartupAppDetails sourceApp, string appPath, string? arguments)
            => CreateTaskInternal(sourceApp.Name, appPath, arguments, elevated: true, forceLongDelay: true, sourceApp);

        private static (bool Success, string Message) CreateTaskInternal(string appName, string appPath, string? arguments, bool elevated, bool forceLongDelay, StartupAppDetails? sourceApp)
        {
            string taskName = $"{(elevated ? "KitLUGIA_Elevated_" : "KitLUGIA_Delayed_")}{appName}";
            string? previousTaskXml = null;
            try
            {
                using (var ts = new TaskService())
                {
                    var previousTask = ts.GetTask(taskName);
                    previousTaskXml = previousTask?.Definition.XmlText;

                    var td = ts.NewTask();
                    td.RegistrationInfo.Description = $"Startup task for {appName} by KitLUGIA (Elevated: {elevated}, Delayed: {forceLongDelay})"
                        + BuildTaskSourceTag(sourceApp);

                    td.Principal.RunLevel = elevated ? TaskRunLevel.Highest : TaskRunLevel.LUA;
                    // CAUSA RAIZ da tarefa elevada "nao funcionar": sem UserId/LogonType o
                    // Principal ficava vazio e o Agendador nao disparava a tarefa no logon
                    // (o RegisterNonAdminTask, que funciona, define os dois). Mesma receita aqui.
                    td.Principal.UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                    td.Principal.LogonType = TaskLogonType.InteractiveToken;

                    var trigger = new LogonTrigger();

                    // Lógica de Tempo:
                    if (forceLongDelay)
                    {
                        trigger.Delay = TimeSpan.FromMinutes(2); // Força 2 min
                    }
                    else if (elevated)
                    {
                        trigger.Delay = TimeSpan.FromSeconds(5); // Padrão admin
                    }
                    else
                    {
                        trigger.Delay = TimeSpan.FromMinutes(2); // Padrão delayed
                    }

                    td.Triggers.Add(trigger);
                    td.Actions.Add(new ExecAction(appPath, arguments, Path.GetDirectoryName(appPath) ?? ""));

                    td.Settings.DisallowStartIfOnBatteries = false;
                    td.Settings.StopIfGoingOnBatteries = false;
                    td.Settings.ExecutionTimeLimit = TimeSpan.Zero;

                    // RegisterTaskDefinition atualiza a tarefa existente sem a janela em que
                    // ela ficaria apagada. Se a nova definição falhar, preserva-se a anterior.
                    ts.RootFolder.RegisterTaskDefinition(taskName, td, TaskCreation.CreateOrUpdate,
                        null, null, td.Principal.LogonType);

                    // Não basta o registro não lançar exceção: reler a tarefa e validar o
                    // destino evita remover a origem se o Agendador persistiu outra definição.
                    var registered = ts.GetTask(taskName)
                        ?? throw new InvalidOperationException("O Agendador não retornou a tarefa após o registro.");
                    var registeredAction = registered.Definition.Actions.OfType<ExecAction>().FirstOrDefault();
                    if (registeredAction == null
                        || !string.Equals(Environment.ExpandEnvironmentVariables(registeredAction.Path).Trim('"'),
                            Environment.ExpandEnvironmentVariables(appPath).Trim('"'), StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(registeredAction.Arguments ?? "", arguments ?? "", StringComparison.Ordinal))
                        throw new InvalidOperationException("A tarefa registrada não corresponde ao executável e aos argumentos solicitados.");
                    if (registered.Definition.Principal.RunLevel != td.Principal.RunLevel)
                        throw new InvalidOperationException("O nível de privilégio da tarefa registrada não corresponde ao solicitado.");
                    if (registered.Definition.Principal.LogonType != td.Principal.LogonType
                        || !string.Equals(registered.Definition.Principal.UserId, td.Principal.UserId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("O usuário ou tipo de logon da tarefa registrada não corresponde ao solicitado.");
                    if (!registered.Definition.Triggers.Any(t => t is LogonTrigger))
                        throw new InvalidOperationException("A tarefa registrada não possui gatilho de logon.");
                }

                string typeMsg = elevated ? "ADMIN" : "NORMAL";
                string delayMsg = forceLongDelay || (!elevated) ? "+ ATRASO" : "";
                return (true, $"Tarefa '{typeMsg} {delayMsg}' criada para {appName}.");
            }
            catch (Exception ex)
            {
                // Se uma atualização de tarefa existente falhar, tenta restaurar a definição
                // XML anterior. A entrada de inicialização original ainda não foi tocada aqui.
                if (!string.IsNullOrWhiteSpace(previousTaskXml))
                {
                    try
                    {
                        using var rollbackService = new TaskService();
                        rollbackService.RootFolder.RegisterTask(taskName, previousTaskXml, TaskCreation.CreateOrUpdate,
                            null, null, TaskLogonType.InteractiveToken);
                    }
                    catch (Exception rollbackEx)
                    {
                        Logger.LogError("StartupManager.TaskRollback " + taskName,
                            $"Falha original: {ex.Message}; falha ao restaurar XML anterior: {rollbackEx.Message}");
                    }
                }
                else
                {
                    try
                    {
                        using var cleanupService = new TaskService();
                        if (cleanupService.GetTask(taskName) != null) cleanupService.RootFolder.DeleteTask(taskName, false);
                    }
                    catch (Exception cleanupEx)
                    {
                        Logger.LogError("StartupManager.TaskCleanup " + taskName, cleanupEx.Message);
                    }
                }
                return (false, $"Erro ao agendar tarefa: {ex.Message}");
            }
        }

        public static bool KitLugiaStartupTaskExists(string taskName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(taskName) || !taskName.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase)) return false;
                using var ts = new TaskService();
                return ts.GetTask(taskName) != null;
            }
            catch { return false; }
        }

        public static string? GetKitLugiaStartupTaskXml(string taskName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(taskName) || !taskName.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase)) return null;
                using var ts = new TaskService();
                return ts.GetTask(taskName)?.Definition.XmlText;
            }
            catch (Exception ex) { Logger.LogWarning("StartupManager.GetTaskXml", ex.Message); return null; }
        }

        public static (bool Success, string Message) RestoreKitLugiaStartupTaskXml(string taskName, string xml)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(taskName) || !taskName.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase))
                    return (false, "Nome de tarefa KitLugia inválido.");
                if (string.IsNullOrWhiteSpace(xml)) return (false, "Definição XML vazia.");
                using var ts = new TaskService();
                ts.RootFolder.RegisterTask(taskName, xml, TaskCreation.CreateOrUpdate,
                    null, null, TaskLogonType.InteractiveToken);
                var restored = ts.GetTask(taskName);
                string NormalizeXml(string value) => XDocument.Parse(value).ToString(SaveOptions.DisableFormatting);
                if (restored == null || !string.Equals(NormalizeXml(restored.Definition.XmlText), NormalizeXml(xml), StringComparison.Ordinal))
                    return (false, "A definição anterior não pôde ser confirmada após a restauração.");
                InvalidateCache();
                return (true, "Definição anterior restaurada.");
            }
            catch (Exception ex) { return (false, $"Falha ao restaurar tarefa anterior: {ex.Message}"); }
        }

        /// <summary>Remove somente uma tarefa KitLugia pelo nome completo já conhecido e confirma a exclusão.</summary>
        public static (bool Success, string Message) RemoveKitLugiaStartupTask(string taskName)
        {
            if (string.IsNullOrWhiteSpace(taskName) || !taskName.StartsWith("KitLUGIA_", StringComparison.OrdinalIgnoreCase))
                return (false, "Nome de tarefa KitLugia inválido.");
            try
            {
                using var ts = new TaskService();
                if (ts.GetTask(taskName) != null) ts.RootFolder.DeleteTask(taskName, false);
                if (ts.GetTask(taskName) != null) return (false, "O Agendador ainda informa que a tarefa existe.");
                InvalidateCache();
                return (true, "Tarefa KitLugia removida.");
            }
            catch (Exception ex) { return (false, $"Falha ao remover tarefa KitLugia: {ex.Message}"); }
        }

        public static (bool Success, string Message) RemoveElevatedStartupTask(string fullTaskName)
        {
            try
            {
                string cleanName = fullTaskName.Replace("KitLUGIA_Elevated_", "").Replace("KitLUGIA_Delayed_", "");
                SetStartupItemState(cleanName, true, true);

                using (var ts = new TaskService())
                {
                    ts.RootFolder.DeleteTask(fullTaskName);
                    return (true, "Tarefa removida. Tentativa de restaurar inicialização padrão feita.");
                }
            }
            catch (Exception ex)
            {
                return (false, $"Erro: {ex.Message}");
            }
        }

        #endregion

        #region KitLugia Parallel Startup (Turbo)

        public static (bool Success, string Message) DelegateToKitLugia(string appName, bool runAsAdmin = true)
        {
            appName = (appName ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
            var app = GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                    .Equals(appName, StringComparison.OrdinalIgnoreCase));
            if (app == null) return (false, "App não encontrado.");
            return DelegateToKitLugia(app, runAsAdmin);
        }

        /// <summary>Aplica o modo Boot Tray à linha exata selecionada, inclusive se já estiver no Tray ou desabilitada.</summary>
        public static (bool Success, string Message) DelegateToKitLugia(StartupAppDetails startupApp, bool runAsAdmin = true)
        {
            try
            {
                if (startupApp == null) return (false, "App não encontrado.");
                string appName = (startupApp.Name ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (string.IsNullOrWhiteSpace(appName)) return (false, "Nome do aplicativo inválido.");

                // Já está no Boot Tray: trocar o modo é uma atualização de configuração,
                // não uma nova delegação. Em item desabilitado, recuperar o comando salvo.
                if (startupApp.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase) || startupApp.IsInBootTray)
                {
                    using var existingKey = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey, true);
                    if (existingKey == null) return (false, "Chave KitLugia não encontrada.");
                    string? command = existingKey.GetValue(appName)?.ToString();
                    if (string.IsNullOrWhiteSpace(command)) command = existingKey.GetValue(appName + "__Backup")?.ToString();
                    if (string.IsNullOrWhiteSpace(command)) command = startupApp.FullCommand;
                    if (string.IsNullOrWhiteSpace(command)) return (false, "Comando original não encontrado.");

                    if (runAsAdmin)
                    {
                        if (!UnregisterNonAdminTask(appName))
                            return (false, "Não foi possível remover a tarefa não-admin. O modo atual foi preservado.");
                    }
                    else
                    {
                        string? executable = null;
                        string? arguments = null;

                        // UWP/MSIX guarda um identificador StartupTask, não uma linha de comando.
                        // O scanner já resolve o executável declarado no manifesto em FilePath.
                        if (command.StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrWhiteSpace(startupApp.FilePath) && File.Exists(startupApp.FilePath))
                                executable = startupApp.FilePath;
                            else
                                return (false, "O item UWP não possui executável acessível no manifesto. O modo atual foi preservado.");
                        }
                        else
                        {
                            ExtractCommandParts(command, out executable, out arguments);
                            if (!string.IsNullOrWhiteSpace(executable) && !File.Exists(executable))
                                executable = ResolveExecutablePath(executable);
                        }

                        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
                            return (false, $"Não foi possível resolver o executável para o modo sem administrador. Comando: {command}");
                        if (!RegisterNonAdminTask(appName, executable, arguments))
                            return (false, "Não foi possível registrar a tarefa não-admin. O modo atual foi preservado.");
                    }

                    existingKey.SetValue(appName, command, RegistryValueKind.String);
                    existingKey.SetValue(appName + "__Admin", runAsAdmin ? "1" : "0", RegistryValueKind.String);
                    foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                    {
                        string backupName = appName + "__Source" + field + "Backup";
                        object? saved = existingKey.GetValue(backupName);
                        if (saved != null) existingKey.SetValue(appName + "__Source" + field, saved, existingKey.GetValueKind(backupName));
                        existingKey.DeleteValue(backupName, false);
                    }
                    existingKey.DeleteValue(appName + "__Backup", false);
                    existingKey.DeleteValue(appName + "__AdminBackup", false);
                    InvalidateCache();
                    return (true, $"'{appName}' atualizado no KitLugia Boot Tray ({(runAsAdmin ? "Admin" : "sem Admin")}).");
                }

                // Reativar primeiro os itens desabilitados para que a delegação use o comando real.
                if (startupApp.Status == StartupStatus.Disabled)
                {
                    var enableResult = SetStartupItemState(startupApp, true, true);
                    if (!enableResult.Success) return (false, $"Não foi possível habilitar '{appName}' antes da conversão: {enableResult.Message}");
                    var refreshed = GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                        a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Equals(appName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(a.FullCommand, startupApp.FullCommand, StringComparison.OrdinalIgnoreCase));
                    refreshed ??= GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                        a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Equals(appName, StringComparison.OrdinalIgnoreCase));
                    if (refreshed == null) return (false, "O item foi habilitado, mas não foi possível localizá-lo novamente para a conversão.");
                    startupApp = refreshed;
                }

                string? nonAdminPath = null;
                string? nonAdminArgs = null;
                if (!runAsAdmin)
                {
                    ExtractCommandParts(startupApp.FullCommand, out nonAdminPath, out nonAdminArgs);
                    // Tarefas externas frequentemente usam nomes de executáveis do Windows
                    // (wscript.exe, rundll32.exe etc.) sem caminho absoluto. Resolver pelo PATH
                    // evita rejeitar comandos válidos como o HERMES_GATEWAY (wscript.exe).
                    if (!string.IsNullOrWhiteSpace(nonAdminPath) && !File.Exists(nonAdminPath))
                        nonAdminPath = ResolveExecutablePath(nonAdminPath);
                    if (string.IsNullOrWhiteSpace(nonAdminPath) || !File.Exists(nonAdminPath))
                        return (false, "Não foi possível resolver o executável. O item continua na inicialização original.");
                    // Preparar e validar a tarefa auxiliar ANTES de retirar a entrada original.
                    if (!RegisterNonAdminTask(appName, nonAdminPath, nonAdminArgs))
                        return (false, "Não foi possível registrar a tarefa não-admin. O item continua na inicialização original.");
                }

                string? sourceHive = startupApp.StartupRegistryHive;
                string? sourcePath = startupApp.StartupRegistryPath;
                string? sourceValueName = startupApp.StartupRegistryValueName;
                RegistryValueKind? sourceKind = startupApp.StartupRegistryValueKind;
                string? sourceTaskPath = null;
                string? sourceTaskXml = null;
                if (startupApp.Location.Contains("Agendador", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(startupApp.StartupTaskPath))
                {
                    // Uma tarefa externa precisa ser restaurada como tarefa, não convertida
                    // acidentalmente em um valor Run. Guardamos a definição XML e o caminho
                    // exato antes de remover a origem.
                    try
                    {
                        using var taskService = new TaskService();
                        var sourceTask = taskService.GetTask(startupApp.StartupTaskPath);
                        if (sourceTask != null)
                        {
                            sourceTaskPath = sourceTask.Path;
                            sourceTaskXml = sourceTask.Definition.XmlText;
                        }
                    }
                    catch (Exception taskReadEx)
                    {
                        Logger.LogError("KitBoot.CaptureTask " + appName, taskReadEx.Message);
                        if (!runAsAdmin) UnregisterNonAdminTask(appName);
                        return (false, "Não foi possível fazer backup da tarefa original; ela foi mantida sem alterações.");
                    }
                    if (string.IsNullOrWhiteSpace(sourceTaskXml))
                    {
                        if (!runAsAdmin) UnregisterNonAdminTask(appName);
                        return (false, "A definição XML da tarefa original não foi encontrada; ela foi mantida sem alterações.");
                    }
                }

                // 1. Remove from standard startup softly
                var removeResult = RemoveStartupItem(startupApp);
                if (!removeResult.Success)
                {
                    if (!runAsAdmin) UnregisterNonAdminTask(appName);
                    return (false, $"Não foi possível mover '{appName}' para o Boot Tray: {removeResult.Message}");
                }

                // Só grava StartupApproved para origens Registry e na mesma hive/subchave
                // do valor removido. Antes, todo item (inclusive UWP e tarefas agendadas)
                // recebia um falso HKCU\...\StartupApproved\Run; além de criar entradas
                // órfãs, isso não desabilitava corretamente uma origem HKLM ou WOW6432Node.
                if (!string.IsNullOrWhiteSpace(sourceHive)
                    && !string.IsNullOrWhiteSpace(sourcePath)
                    && !string.IsNullOrWhiteSpace(sourceValueName))
                {
                    try
                    {
                        RegistryKey approvedBase = sourceHive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                            ? Registry.LocalMachine : Registry.CurrentUser;
                        bool is32Bit = sourcePath.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
                        bool isRunOnce = sourcePath.Contains("RunOnce", StringComparison.OrdinalIgnoreCase);
                        string approvedPath = $"{StartupApprovedRoot}\\{ApprovedSubKeyLeaf(sourcePath, is32Bit, isRunOnce)}";
                        using var approved = approvedBase.OpenSubKey(approvedPath, writable: true)
                            ?? approvedBase.CreateSubKey(approvedPath);
                        approved?.SetValue(sourceValueName, BuildApprovedData(false), RegistryValueKind.Binary);
                    }
                    catch (Exception approvedEx)
                    {
                        Logger.LogWarning("KitBoot.StartupApproved " + appName, approvedEx.Message);
                    }
                }

                // 2. Add to KitLugia list
                using var key = Registry.CurrentUser.CreateSubKey(KitLugiaStartupKey);
                if (key != null)
                {
                    key.SetValue(appName, startupApp.FullCommand);
                    key.SetValue(appName + "__Admin", runAsAdmin ? "1" : "0");
                    if (!string.IsNullOrWhiteSpace(sourceHive)
                        && !string.IsNullOrWhiteSpace(sourcePath)
                        && !string.IsNullOrWhiteSpace(sourceValueName))
                    {
                        key.SetValue(appName + "__SourceHive", sourceHive, RegistryValueKind.String);
                        key.SetValue(appName + "__SourcePath", sourcePath, RegistryValueKind.String);
                        key.SetValue(appName + "__SourceValueName", sourceValueName, RegistryValueKind.String);
                        key.SetValue(appName + "__SourceKind", (sourceKind ?? RegistryValueKind.String).ToString(), RegistryValueKind.String);
                    }
                    if (!string.IsNullOrWhiteSpace(sourceTaskPath) && !string.IsNullOrWhiteSpace(sourceTaskXml))
                    {
                        key.SetValue(appName + "__SourceTaskPath", sourceTaskPath, RegistryValueKind.String);
                        key.SetValue(appName + "__SourceTaskXml", sourceTaskXml, RegistryValueKind.String);
                    }
                    // Um item homônimo pode ter sido removido/restaurado anteriormente.
                    // Não deixe o snapshot antigo (por exemplo, XML de uma tarefa) contaminar
                    // a nova origem que acabou de ser registrada no Tray.
                    ClearBootTraySourceBackup(appName);
                    InvalidateCache();
                }
                else
                {
                    if (!runAsAdmin) UnregisterNonAdminTask(appName);
                    bool restoredExact = false;
                    if (!string.IsNullOrWhiteSpace(sourceHive) && !string.IsNullOrWhiteSpace(sourcePath)
                        && !string.IsNullOrWhiteSpace(sourceValueName))
                    {
                        try
                        {
                            RegistryKey sourceBase = sourceHive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                                ? Registry.LocalMachine : Registry.CurrentUser;
                            using var sourceKey = sourceBase.OpenSubKey(sourcePath, writable: true) ?? sourceBase.CreateSubKey(sourcePath);
                            if (sourceKey != null)
                            {
                                sourceKey.SetValue(sourceValueName, startupApp.FullCommand, sourceKind ?? RegistryValueKind.String);
                                restoredExact = true;
                            }
                        }
                        catch (Exception restoreEx) { Logger.LogError("KitBoot.DelegateRollback " + appName, restoreEx.Message); }
                    }
                    if (!restoredExact) RestoreRemovedItem(appName);
                    return (false, "Não foi possível salvar o item no KitLugia. A entrada original foi restaurada quando possível.");
                }

                string suffix = runAsAdmin ? "" : " (sem Admin)";
                return (true, $"'{appName}' agora iniciará via Turbo Boot (KitLugia){suffix}.");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        public static (bool Success, string Message) RemoveFromKitLugia(string appName)
        {
            try
            {
                appName = (appName ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (string.IsNullOrWhiteSpace(appName))
                    return (false, "Nome do aplicativo inválido.");

                using var key = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey, true);
                bool hasEntry = key != null && (key.GetValue(appName) != null || key.GetValue(appName + "__Backup") != null);

                // O histórico pode desfazer uma operação depois que o item já saiu do Tray.
                // Preserve a origem exata fora da chave volátil do Tray antes de apagá-la.
                // Sem isso, uma tarefa externa (ex.: HERMES_GATEWAY) perde o XML e não pode
                // ser recriada pelo RestoreToNormal quando a operação é desfeita.
                if (hasEntry && key != null)
                {
                    try
                    {
                        using var sourceBackup = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                        if (sourceBackup == null)
                            return (false, "Não foi possível preservar os metadados da origem; o Boot Tray foi mantido.");

                        foreach (string backupName in GetBootTraySourceBackupValueNames(appName))
                            sourceBackup.DeleteValue(backupName, false);
                        foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" })
                        {
                            string sourceName = appName + "__Source" + field;
                            object? value = key.GetValue(sourceName);
                            if (value != null)
                                sourceBackup.SetValue(GetBootTraySourceBackupValueName(appName, field), value, key.GetValueKind(sourceName));
                        }
                    }
                    catch (Exception backupEx)
                    {
                        Logger.LogError("StartupManager.PreserveBootTraySource " + appName, backupEx.Message);
                        return (false, "Não foi possível preservar a origem original; o Boot Tray foi mantido: " + backupEx.Message);
                    }
                }

                if (!UnregisterNonAdminTask(appName))
                    return (false, $"Não foi possível remover a tarefa auxiliar de '{appName}'. As configurações e backups foram preservados.");

                // Operação idempotente: o histórico pode pedir a remoção novamente após
                // outra ação já ter retirado o item do Tray. Não transforme isso em falha.
                if (!hasEntry || key == null)
                    return (true, $"'{appName}' já estava fora do KitLugia Boot Tray.");

                key.DeleteValue(appName, false);
                key.DeleteValue(appName + "__Admin", false);
                key.DeleteValue(appName + "__Backup", false);
                key.DeleteValue(appName + "__AdminBackup", false);
                foreach (string field in new[] { "Hive", "Path", "ValueName", "Kind", "HiveBackup", "PathBackup", "ValueNameBackup", "KindBackup", "TaskPath", "TaskXml" })
                    key.DeleteValue(appName + "__Source" + field, false);
                InvalidateCache();
                return (true, $"'{appName}' removido do KitLugia com sucesso.");
            }
            catch (Exception ex) { return (false, $"Erro ao remover: {ex.Message}"); }
        }

        private static string GetBootTraySourceBackupValueName(string appName, string field)
            => appName + "__BootTraySource" + field;

        private static void ClearBootTraySourceBackup(string appName)
        {
            try
            {
                using var sourceBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, writable: true);
                if (sourceBackup == null) return;
                foreach (string valueName in GetBootTraySourceBackupValueNames(appName))
                    sourceBackup.DeleteValue(valueName, false);
            }
            catch (Exception ex) { Logger.LogWarning("StartupManager", "Não foi possível limpar snapshot antigo do Boot Tray: " + ex.Message); }
        }

        internal static string ResolveBootTraySourceMetadata(string? trayValue, string? backupValue)
            => !string.IsNullOrWhiteSpace(trayValue) ? trayValue : backupValue ?? "";

        // Um item externo que sai do Boot Tray reaparece pelo backup legado
        // __Command/__Location. Reanexar seu caminho original evita procurar a tarefa
        // por nome em todas as pastas e permite usar o XML preservado para recriá-la.
        internal static void ApplyRemovedTaskSourceMetadata(StartupAppDetails app, string? savedTaskPath)
        {
            if (app == null || string.IsNullOrWhiteSpace(savedTaskPath)) return;
            if (!app.Location.Contains("Agendador", StringComparison.OrdinalIgnoreCase)) return;
            app.StartupTaskPath = savedTaskPath.Trim();
        }

        internal static string SetScheduledTaskXmlEnabled(string xml, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(xml)) throw new ArgumentException("XML da tarefa vazio.", nameof(xml));
            var document = XDocument.Parse(xml, LoadOptions.None);
            var taskRoot = document.Root ?? throw new InvalidOperationException("XML sem elemento Task raiz.");
            var ns = taskRoot.Name.Namespace;
            var settings = taskRoot.Elements().FirstOrDefault(element => element.Name.LocalName == "Settings");
            if (settings == null)
            {
                settings = new XElement(ns + "Settings");
                var principal = taskRoot.Elements().FirstOrDefault(element => element.Name.LocalName == "Principals");
                if (principal != null) principal.AddBeforeSelf(settings);
                else taskRoot.Add(settings);
            }
            var enabledElement = settings.Elements().FirstOrDefault(element => element.Name.LocalName == "Enabled");
            if (enabledElement == null) settings.Add(new XElement(ns + "Enabled", enabled ? "true" : "false"));
            else enabledElement.Value = enabled ? "true" : "false";
            return document.ToString(SaveOptions.DisableFormatting);
        }

        // Helper puro compartilhado com os testes de regressão. Mantém os nomes dos
        // campos centralizados para que o backup e a restauração não divirjam.
        internal static string[] GetBootTraySourceBackupValueNames(string appName)
            => new[] { "Hive", "Path", "ValueName", "Kind", "TaskPath", "TaskXml" }
                .Select(field => GetBootTraySourceBackupValueName(appName, field)).ToArray();

        public static (bool Success, string Message) RestoreToNormal(string appName)
        {
            appName = (appName ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
            var app = GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                    .Equals(appName, StringComparison.OrdinalIgnoreCase));
            return app == null ? (false, "App não encontrado.") : RestoreToNormal(app);
        }

        /// <summary>Restaura exatamente a linha selecionada ao modo padrão, inclusive itens elevados e desabilitados.</summary>
        public static (bool Success, string Message) RestoreToNormal(StartupAppDetails startupApp)
        {
            if (startupApp == null) return (false, "App não encontrado.");
            string appName = (startupApp.Name ?? "").Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(appName)) return (false, "Nome do aplicativo inválido.");

            try
            {
                if (startupApp.Status == StartupStatus.Disabled)
                {
                    var enable = SetStartupItemState(startupApp, true, true);
                    if (!enable.Success) return (false, "Não foi possível reativar o item antes da restauração: " + enable.Message);
                    startupApp = GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                        a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                            .Equals(appName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(a.FullCommand, startupApp.FullCommand, StringComparison.OrdinalIgnoreCase))
                        ?? GetStartupAppsWithDetails(true).FirstOrDefault(a =>
                            a.Name.Replace(" [Desabilitado]", "", StringComparison.OrdinalIgnoreCase)
                                .Equals(appName, StringComparison.OrdinalIgnoreCase))
                        ?? startupApp;
                }

                if (startupApp.Location.Contains("Turbo Boot", StringComparison.OrdinalIgnoreCase) || startupApp.IsInBootTray)
                {
                    // Prepara o destino antes de remover a configuração do Boot Tray.
                    // Assim, uma falha ao abrir/escrever Run não deixa o app sem inicialização.
                    string command = startupApp.FullCommand;
                    if (string.IsNullOrWhiteSpace(command)) return (false, "Comando original do Boot Tray não encontrado.");
                    string? sourceTaskPath = null;
                    string? sourceTaskXml = null;
                    try
                    {
                        using var trayMetadata = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey);
                        sourceTaskPath = trayMetadata?.GetValue(appName + "__SourceTaskPath")?.ToString();
                        sourceTaskXml = trayMetadata?.GetValue(appName + "__SourceTaskXml")?.ToString();
                    }
                    catch (Exception metadataEx) { Logger.LogWarning("StartupManager", "Falha ao ler metadados da tarefa original: " + metadataEx.Message); }
                    if (string.IsNullOrWhiteSpace(sourceTaskPath) || string.IsNullOrWhiteSpace(sourceTaskXml))
                    {
                        try
                        {
                            using var sourceBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                            sourceTaskPath = ResolveBootTraySourceMetadata(sourceTaskPath,
                                sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "TaskPath"))?.ToString());
                            sourceTaskXml = ResolveBootTraySourceMetadata(sourceTaskXml,
                                sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "TaskXml"))?.ToString());
                        }
                        catch (Exception metadataEx) { Logger.LogWarning("StartupManager", "Falha ao ler backup da tarefa original: " + metadataEx.Message); }
                    }

                    // UWP/MSIX deve voltar à StartupTask nativa. Nunca grave o identificador
                    // "StartupTask: ..." como se fosse um executável em HKCU\Run.
                    if (command.StartsWith("StartupTask:", StringComparison.OrdinalIgnoreCase))
                    {
                        string aumid = command.Substring("StartupTask:".Length).Trim();
                        try
                        {
                            if (aumid.Contains('!'))
                            {
                                int bang = aumid.IndexOf('!');
                                string appFamily = aumid[..bang];
                                string taskId = aumid[(bang + 1)..];
                                string statePath = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{appFamily}\{taskId}";
                                using var stateKey = Registry.CurrentUser.OpenSubKey(statePath, writable: true);
                                if (stateKey == null) return (false, "A StartupTask UWP original não foi encontrada; o Boot Tray foi preservado.");
                                stateKey.SetValue("State", 2, RegistryValueKind.DWord);
                            }
                            else
                            {
                                string statePath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks\" + aumid.TrimStart('\\');
                                using var stateKey = Registry.CurrentUser.OpenSubKey(statePath, writable: true);
                                if (stateKey == null) return (false, "A StartupTask do Explorer não foi encontrada; o Boot Tray foi preservado.");
                                stateKey.SetValue("State", 1, RegistryValueKind.DWord);
                            }
                            var removeUwpTray = RemoveFromKitLugia(appName);
                            if (!removeUwpTray.Success)
                            {
                                // Reverte a StartupTask para não deixar duas fontes ativas.
                                try
                                {
                                    if (aumid.Contains('!'))
                                    {
                                        int bang = aumid.IndexOf('!');
                                        string statePath = $@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\{aumid[..bang]}\{aumid[(bang + 1)..]}";
                                        using var stateKey = Registry.CurrentUser.OpenSubKey(statePath, writable: true);
                                        stateKey?.SetValue("State", 1, RegistryValueKind.DWord);
                                    }
                                    else
                                    {
                                        using var stateKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupTasks\" + aumid.TrimStart('\\'), writable: true);
                                        stateKey?.SetValue("State", 0, RegistryValueKind.DWord);
                                    }
                                }
                                catch (Exception rollbackEx) { Logger.LogError("StartupManager.UwpRestoreRollback " + appName, rollbackEx.Message); }
                                return (false, "Não foi possível remover o Boot Tray; a StartupTask UWP foi revertida: " + removeUwpTray.Message);
                            }
                            ClearBootTraySourceBackup(appName);
                            InvalidateCache();
                            return (true, $"'{appName}' restaurado à inicialização UWP nativa do Windows.");
                        }
                        catch (Exception uwpEx) { return (false, $"Falha ao restaurar a StartupTask UWP: {uwpEx.Message}"); }
                    }

                    // Tarefas externas retornam ao mesmo caminho e com a definição XML original.
                    if (!string.IsNullOrWhiteSpace(sourceTaskPath) && !string.IsNullOrWhiteSpace(sourceTaskXml))
                    {
                        bool taskCreated = false;
                        try
                        {
                            string trimmedPath = sourceTaskPath.TrimStart('\\');
                            int lastSlash = trimmedPath.LastIndexOf('\\');
                            string taskName = lastSlash >= 0 ? trimmedPath[(lastSlash + 1)..] : trimmedPath;
                            string folderPath = lastSlash >= 0 ? "\\" + trimmedPath[..lastSlash] : "\\";
                            using var taskService = new TaskService();
                            var folder = taskService.GetFolder(folderPath);
                            folder.RegisterTask(taskName, sourceTaskXml, TaskCreation.CreateOrUpdate, null, null, TaskLogonType.InteractiveToken);
                            var restoredTask = taskService.GetTask(sourceTaskPath);
                            if (restoredTask == null || !restoredTask.Enabled)
                                throw new InvalidOperationException("A tarefa restaurada não foi encontrada ou está desabilitada.");
                            taskCreated = true;
                            var removeTaskTray = RemoveFromKitLugia(appName);
                            if (!removeTaskTray.Success)
                            {
                                (restoredTask.Folder ?? taskService.RootFolder).DeleteTask(restoredTask.Name, false);
                                return (false, "Não foi possível remover o Boot Tray; a tarefa original foi revertida: " + removeTaskTray.Message);
                            }
                            ClearBootTraySourceBackup(appName);
                            InvalidateCache();
                            return (true, $"'{appName}' restaurado à tarefa agendada original ({sourceTaskPath}).");
                        }
                        catch (Exception taskRestoreEx)
                        {
                            if (taskCreated)
                            {
                                try
                                {
                                    using var rollbackTasks = new TaskService();
                                    var partialTask = rollbackTasks.GetTask(sourceTaskPath);
                                    if (partialTask != null) (partialTask.Folder ?? rollbackTasks.RootFolder).DeleteTask(partialTask.Name, false);
                                }
                                catch (Exception rollbackEx) { Logger.LogError("StartupManager.RestoreTaskRollback " + appName, rollbackEx.Message); }
                            }
                            Logger.LogError("StartupManager.RestoreTask " + appName, taskRestoreEx.Message);
                            return (false, $"Falha ao restaurar a tarefa original; o Boot Tray foi preservado: {taskRestoreEx.Message}");
                        }
                    }
                    string? backupHive = null;
                    string? backupPath = null;
                    string? backupValueName = null;
                    RegistryValueKind? backupKind = null;
                    try
                    {
                        using var sourceBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                        backupHive = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "Hive"))?.ToString();
                        backupPath = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "Path"))?.ToString();
                        backupValueName = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "ValueName"))?.ToString();
                        string? kindText = sourceBackup?.GetValue(GetBootTraySourceBackupValueName(appName, "Kind"))?.ToString();
                        if (Enum.TryParse(kindText, out RegistryValueKind parsedKind)) backupKind = parsedKind;
                    }
                    catch (Exception metadataEx) { Logger.LogWarning("StartupManager", "Falha ao ler backup da origem do Registro: " + metadataEx.Message); }
                    string targetHive = startupApp.StartupRegistryHive ?? backupHive ?? "HKCU";
                    string targetPath = startupApp.StartupRegistryPath ?? backupPath ?? @"Software\Microsoft\Windows\CurrentVersion\Run";
                    string targetValueName = startupApp.StartupRegistryValueName ?? backupValueName ?? appName;
                    RegistryValueKind targetKind = startupApp.StartupRegistryValueKind ?? backupKind ?? RegistryValueKind.String;
                    // Compatibilidade com itens movidos para o Boot Tray antes da inclusão dos
                    // metadados: BackupStartupItem já guardava a localização textual original.
                    if (string.IsNullOrWhiteSpace(startupApp.StartupRegistryHive) && string.IsNullOrWhiteSpace(backupHive))
                    {
                        try
                        {
                            using var legacyBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                            string legacyLocation = legacyBackup?.GetValue(appName + "__Location")?.ToString() ?? "";
                            if (legacyLocation.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase)
                                || legacyLocation.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
                            {
                                targetHive = legacyLocation.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ? "HKLM" : "HKCU";
                                targetPath = legacyLocation.StartsWith("HKLM\\WOW6432Node\\", StringComparison.OrdinalIgnoreCase)
                                    ? legacyLocation.Substring("HKLM\\WOW6432Node\\".Length)
                                    : legacyLocation.Substring(legacyLocation.IndexOf('\\') + 1);
                                targetValueName = appName;
                            }
                        }
                        catch (Exception legacyEx) { Logger.LogWarning("StartupManager", "Não foi possível ler a origem legada do Boot Tray: " + legacyEx.Message); }
                    }
                    RegistryKey targetBase = targetHive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                        ? Registry.LocalMachine : Registry.CurrentUser;
                    using var runKey = targetBase.OpenSubKey(targetPath, writable: true) ?? targetBase.CreateSubKey(targetPath);
                    if (runKey == null) return (false, $"Não foi possível abrir {targetHive}\\{targetPath}. O Boot Tray foi preservado.");

                    object? previousValue = runKey.GetValue(targetValueName);
                    RegistryValueKind? previousKind = previousValue == null ? null : runKey.GetValueKind(targetValueName);
                    runKey.SetValue(targetValueName, command, targetKind);
                    var removeTray = RemoveFromKitLugia(appName);
                    if (!removeTray.Success)
                    {
                        if (previousValue != null && previousKind.HasValue)
                            runKey.SetValue(targetValueName, previousValue, previousKind.Value);
                        else
                            runKey.DeleteValue(targetValueName, false);
                        return (false, "Não foi possível remover a configuração do Boot Tray; a restauração foi revertida: " + removeTray.Message);
                    }

                    ClearBootTraySourceBackup(appName);
                    InvalidateCache();
                    return (true, $"'{appName}' restaurado para a inicialização padrão do Windows.");
                }

                if (startupApp.Location.Contains("Agendador", StringComparison.OrdinalIgnoreCase)
                    && startupApp.Location.Contains("KitLugia", StringComparison.OrdinalIgnoreCase)
                    && (startupApp.StartupTaskPath?.StartsWith("\\KitLUGIA_Elevated_", StringComparison.OrdinalIgnoreCase) == true
                        || startupApp.StartupTaskPath?.StartsWith("\\KitLUGIA_Delayed_", StringComparison.OrdinalIgnoreCase) == true))
                {
                    string command = startupApp.FullCommand;
                    if (string.IsNullOrWhiteSpace(command)) return (false, "Comando da tarefa elevada não encontrado.");
                    string targetHive = startupApp.StartupRegistryHive ?? "HKCU";
                    string targetPath = startupApp.StartupRegistryPath ?? @"Software\Microsoft\Windows\CurrentVersion\Run";
                    string targetValueName = startupApp.StartupRegistryValueName ?? appName;
                    RegistryValueKind targetKind = startupApp.StartupRegistryValueKind ?? RegistryValueKind.String;
                    // Tarefas elevadas antigas não carregavam a tag de origem. Recuperar a
                    // localização que BackupStartupItem guardou antes da conversão.
                    if (string.IsNullOrWhiteSpace(startupApp.StartupRegistryHive))
                    {
                        try
                        {
                            using var legacyBackup = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                            string legacyLocation = legacyBackup?.GetValue(appName + "__Location")?.ToString() ?? "";
                            if (legacyLocation.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase)
                                || legacyLocation.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
                            {
                                targetHive = legacyLocation.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase) ? "HKLM" : "HKCU";
                                targetPath = legacyLocation.StartsWith("HKLM\\WOW6432Node\\", StringComparison.OrdinalIgnoreCase)
                                    ? legacyLocation.Substring("HKLM\\WOW6432Node\\".Length)
                                    : legacyLocation.Substring(legacyLocation.IndexOf('\\') + 1);
                                targetValueName = appName;
                            }
                        }
                        catch (Exception legacyEx) { Logger.LogWarning("StartupManager", "Não foi possível ler a origem legada da tarefa elevada: " + legacyEx.Message); }
                    }
                    RegistryKey targetBase = targetHive.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                        ? Registry.LocalMachine : Registry.CurrentUser;
                    using var key = targetBase.OpenSubKey(targetPath, writable: true) ?? targetBase.CreateSubKey(targetPath);
                    if (key == null) return (false, $"Não foi possível abrir {targetHive}\\{targetPath}. A tarefa elevada foi preservada.");
                    object? previousValue = key.GetValue(targetValueName);
                    RegistryValueKind? previousKind = previousValue == null ? null : key.GetValueKind(targetValueName);
                    key.SetValue(targetValueName, command, targetKind);
                    var remove = RemoveStartupItem(startupApp);
                    if (!remove.Success)
                    {
                        if (previousValue != null && previousKind.HasValue)
                            key.SetValue(targetValueName, previousValue, previousKind.Value);
                        else
                            key.DeleteValue(targetValueName, false);
                        return (false, "Não foi possível remover a tarefa elevada; a restauração foi revertida: " + remove.Message);
                    }
                    InvalidateCache();
                    return (true, $"'{appName}' restaurado para a inicialização padrão do Windows.");
                }

                if (startupApp.Status == StartupStatus.Enabled)
                    return (true, $"'{appName}' já estava na inicialização padrão.");

                return (false, "Este tipo de tarefa não pode ser convertido automaticamente para a inicialização padrão.");
            }
            catch (Exception ex) { return (false, $"Erro ao restaurar '{appName}': {ex.Message}"); }
        }

        #region Dormant Task Scheduler (non-admin launch)

        private static string GetNonAdminTaskName(string appName)
        {
            return "KitLUGIA_NonAdmin_" + appName;
        }

        private static (int Pid, string? ImagePath)? FindRunningProcess(string processName, string? expectedExecutable)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            try
            {
                var processes = System.Diagnostics.Process.GetProcessesByName(processName);
                try
                {
                    foreach (var process in processes)
                    {
                        string? imagePath = null;
                        try { imagePath = process.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrWhiteSpace(expectedExecutable) && Path.IsPathRooted(expectedExecutable)
                            && !string.IsNullOrWhiteSpace(imagePath)
                            && !string.Equals(Path.GetFullPath(imagePath), Path.GetFullPath(expectedExecutable), StringComparison.OrdinalIgnoreCase))
                            continue;
                        return (process.Id, imagePath);
                    }
                    return null;
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
            catch { return null; }
        }

        public static bool RegisterNonAdminTask(string appName, string path, string? args)
        {
            string taskName = GetNonAdminTaskName(appName);
            string? previousTaskXml = null;
            try
            {
                using var ts = new TaskService();
                previousTaskXml = ts.GetTask(taskName)?.Definition.XmlText;

                var td = ts.NewTask();
                td.RegistrationInfo.Description = $"Non-admin startup: {appName} (KitLUGIA)";
                td.Principal.LogonType = TaskLogonType.InteractiveToken;
                string currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
                td.Principal.UserId = currentUser;
                td.Settings.DisallowStartIfOnBatteries = false;
                td.Settings.StopIfGoingOnBatteries = false;
                td.Settings.ExecutionTimeLimit = TimeSpan.Zero;
                td.Settings.Hidden = true;
                td.Settings.WakeToRun = false;
                td.Triggers.Add(new LogonTrigger());
                td.Actions.Add(new ExecAction(path, args ?? "", Path.GetDirectoryName(path) ?? ""));
                ts.RootFolder.RegisterTaskDefinition(taskName, td, TaskCreation.CreateOrUpdate,
                    currentUser, null, td.Principal.LogonType);
                var registered = ts.GetTask(taskName);
                var registeredAction = registered?.Definition.Actions.OfType<ExecAction>().FirstOrDefault();
                string? registeredUser = registered?.Definition.Principal.UserId;
                bool userMatches = false;
                try
                {
                    string expectedSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
                    string actualSid = string.IsNullOrWhiteSpace(registeredUser) ? "" :
                        (registeredUser.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                            ? registeredUser
                            : ((System.Security.Principal.NTAccount)new System.Security.Principal.NTAccount(registeredUser))
                                .Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value);
                    userMatches = !string.IsNullOrWhiteSpace(expectedSid)
                        && string.Equals(expectedSid, actualSid, StringComparison.OrdinalIgnoreCase);
                }
                catch { userMatches = string.Equals(registeredUser, currentUser, StringComparison.OrdinalIgnoreCase); }
                string? registeredPath = registeredAction?.Path;
                bool pathMatches = !string.IsNullOrWhiteSpace(registeredPath)
                    && string.Equals(Environment.ExpandEnvironmentVariables(registeredPath).Trim('"'),
                        Environment.ExpandEnvironmentVariables(path).Trim('"'), StringComparison.OrdinalIgnoreCase);
                bool argsMatch = string.Equals(registeredAction?.Arguments ?? "", args ?? "", StringComparison.Ordinal);
                bool hasLogonTrigger = registered?.Definition.Triggers.Any(t => t is LogonTrigger) == true;
                bool valid = registered != null && registered.Enabled
                    && registered.Definition.Principal.LogonType == TaskLogonType.InteractiveToken
                    && userMatches
                    && hasLogonTrigger
                    && registeredAction != null
                    && pathMatches && argsMatch;
                if (!valid)
                {
                    string details = $"enabled={registered?.Enabled}; logon={registered?.Definition.Principal.LogonType}; user='{registeredUser}' (esperado '{currentUser}', SID compatível={userMatches}); logonTrigger={hasLogonTrigger}; exe='{registeredPath}' (esperado '{path}', compatível={pathMatches}); args='{registeredAction?.Arguments}' (compatível={argsMatch})";
                    throw new InvalidOperationException("A tarefa não-admin foi registrada, mas falhou na validação: " + details);
                }
                Logger.Log($"[KitBoot] Tarefa não-admin validada: {appName}; tarefa={registered!.Path}; usuário={registered.Definition.Principal.UserId}; executável=\"{path}\" {args}".TrimEnd());
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    using var rollbackService = new TaskService();
                    if (!string.IsNullOrWhiteSpace(previousTaskXml))
                        rollbackService.RootFolder.RegisterTask(taskName, previousTaskXml, TaskCreation.CreateOrUpdate,
                            null, null, TaskLogonType.InteractiveToken);
                    else if (rollbackService.GetTask(taskName) != null)
                        rollbackService.RootFolder.DeleteTask(taskName, false);
                }
                catch (Exception rollbackEx) { Logger.LogError("KitBoot.RegisterNonAdminTask.Rollback " + appName, rollbackEx.Message); }
                Logger.LogError("KitBoot.RegisterNonAdminTask " + appName, ex.Message);
                return false;
            }
        }

        public static bool UnregisterNonAdminTask(string appName)
        {
            try
            {
                string taskName = GetNonAdminTaskName(appName);
                using var ts = new TaskService();
                if (ts.GetTask(taskName) != null)
                {
                    ts.RootFolder.DeleteTask(taskName, false);
                    if (ts.GetTask(taskName) != null) return false;
                    Logger.Log($"[KitBoot] Tarefa não-admin removida: {appName}");
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogError("KitBoot.UnregisterNonAdminTask " + appName, ex.Message);
                return false;
            }
        }

        public static bool RunNonAdminTask(string appName)
        {
            try
            {
                string taskName = GetNonAdminTaskName(appName);
                using var ts = new TaskService();
                var task = ts.GetTask(taskName);
                if (task == null)
                {
                    Logger.LogError("KitBoot.RunNonAdminTask " + appName, $"Tarefa '{taskName}' não existe. O aplicativo não foi solicitado ao Agendador.");
                    return false;
                }
                if (!task.Enabled)
                {
                    Logger.LogError("KitBoot.RunNonAdminTask " + appName, $"Tarefa '{taskName}' está desabilitada.");
                    return false;
                }

                string executable = "";
                string arguments = "";
                if (task.Definition.Actions.OfType<ExecAction>().FirstOrDefault() is ExecAction action)
                {
                    executable = action.Path;
                    arguments = action.Arguments ?? "";
                }

                string targetProcess = System.IO.Path.GetFileNameWithoutExtension(executable);
                string? expectedTargetPath = executable;
                int processStartIndex = arguments.IndexOf("--processStart", StringComparison.OrdinalIgnoreCase);
                if (processStartIndex >= 0)
                {
                    string processStartTarget = arguments.Substring(processStartIndex + "--processStart".Length)
                        .TrimStart('=', ' ');
                    string[] targetParts = processStartTarget.Split(new[] { ' ', '"', '\'' },
                        StringSplitOptions.RemoveEmptyEntries);
                    if (targetParts.Length > 0)
                    {
                        targetProcess = System.IO.Path.GetFileNameWithoutExtension(targetParts[0]);
                        expectedTargetPath = Path.IsPathRooted(targetParts[0]) ? targetParts[0] : null;
                    }
                }

                var processBefore = FindRunningProcess(targetProcess, expectedTargetPath);
                bool wasAlreadyRunning = processBefore.HasValue;

                task.Run();
                Logger.Log($"[KitBoot] Solicitação enviada ao Agendador: {appName}; tarefa={task.Path}; estado após solicitação={task.State}; último resultado anterior=0x{task.LastTaskResult:X8}; alvo={targetProcess}; já estava em execução={wasAlreadyRunning}.");

                if (!wasAlreadyRunning && !string.IsNullOrWhiteSpace(targetProcess))
                {
                    // O Agendador pode levar alguns segundos para iniciar launchers como Discord Update.exe.
                    // A verificação roda em thread própria e nunca bloqueia a inicialização do KitLugia.
                    new System.Threading.Thread(() =>
                    {
                        try
                        {
                            for (int attempt = 0; attempt < 45; attempt++)
                            {
                                System.Threading.Thread.Sleep(2000);
                                var foundProcess = FindRunningProcess(targetProcess, expectedTargetPath);
                                if (foundProcess.HasValue)
                                {
                                    string taskSnapshot = "estado indisponível";
                                    try
                                    {
                                        using var verifyService = new TaskService();
                                        var verifyTask = verifyService.GetTask(taskName);
                                        if (verifyTask != null)
                                            taskSnapshot = $"estado={verifyTask.State}; último resultado=0x{verifyTask.LastTaskResult:X8}; última execução={verifyTask.LastRunTime:O}";
                                    }
                                    catch (Exception verifyEx) { taskSnapshot = "estado indisponível: " + verifyEx.Message; }
                                    Logger.Log($"[KitBoot] PROCESSO DETECTADO: '{targetProcess}' PID={foundProcess.Value.Pid}; imagem={foundProcess.Value.ImagePath ?? "não acessível"}; solicitado por '{appName}' após {(attempt + 1) * 2}s; tarefa={taskSnapshot}. A detecção do processo é uma correlação, não prova causalidade.");
                                    return;
                                }
                            }
                            string finalTaskSnapshot = "estado indisponível";
                            try
                            {
                                using var verifyService = new TaskService();
                                var verifyTask = verifyService.GetTask(taskName);
                                if (verifyTask != null)
                                    finalTaskSnapshot = $"estado={verifyTask.State}; último resultado=0x{verifyTask.LastTaskResult:X8}; última execução={verifyTask.LastRunTime:O}";
                            }
                            catch (Exception verifyEx) { finalTaskSnapshot = "estado indisponível: " + verifyEx.Message; }
                            Logger.LogWarning("KitBoot", $"VERIFICAÇÃO: o processo '{targetProcess}' não apareceu em 90s após solicitar '{appName}'. Tarefa: {finalTaskSnapshot}. Confira usuário, permissões e comando.");
                        }
                        catch (Exception ex) { Logger.LogWarning("KitBoot.VerifyLaunch " + appName, ex.Message); }
                    }) { IsBackground = true, Name = "KitBoot-Verify-" + appName }.Start();
                }
                return true;
            }
            catch (Exception ex) { Logger.LogError("KitBoot.RunNonAdminTask " + appName, ex.Message); return false; }
        }

        #endregion

        public static void LaunchTurboAppsNonAdmin()
        {
            LaunchTurboApps(true);
        }

        public static void LaunchTurboApps(bool? forceNonAdmin = null)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KitLugiaStartupKey);
                if (key == null)
                {
                    Logger.Log("[KitBoot] Nenhum aplicativo configurado: a chave StartupApps não existe.");
                    return;
                }

                int scheduledCount = 0;

                foreach (var name in key.GetValueNames())
                {
                    if (IsKitLugiaMetadataValueName(name)
                        || name.EndsWith("__Backup", StringComparison.OrdinalIgnoreCase)) continue;
                    string command = key.GetValue(name)?.ToString() ?? "";
                    if (string.IsNullOrEmpty(command)) continue;

                    bool runAsAdmin = forceNonAdmin ?? (key.GetValue(name + "__Admin")?.ToString() != "0");
                    scheduledCount++;
                    Logger.Log($"[KitBoot] Preparando abertura: {name}; modo={(runAsAdmin ? "direto/elevado" : "tarefa sem elevação")}; comando={command}");

                    // OTIMIZAÇÃO: Thread.Start garante concorrência absoluta e imediata.
                    // O Task.Run usa o ThreadPool que, em picos de estresse de CPU na inicialização,
                    // pode enfileirar tarefas (ex: Discord ficar na fila do Opera).
                    new System.Threading.Thread(() =>
                    {
                        try
                        {
                            ExtractCommandParts(command, out string? path, out string? args);
                            if (string.IsNullOrEmpty(path)) return;

                            if (runAsAdmin)
                            {
                                var startInfo = new ProcessStartInfo
                                {
                                    FileName = path,
                                    Arguments = args,
                                    UseShellExecute = true,
                                    WindowStyle = ProcessWindowStyle.Normal,
                                    WorkingDirectory = Path.GetDirectoryName(path) ?? ""
                                };
                                var started = Process.Start(startInfo);
                                Logger.Log(started != null
                                    ? $"[KitBoot] Processo iniciado diretamente: {name}; PID={started.Id}; executável=\"{path}\" {args}".TrimEnd()
                                    : $"[KitBoot] O Windows não retornou um processo ao iniciar '{name}' diretamente.");
                            }
                            else
                            {
                                RunNonAdminTask(name);
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }){ IsBackground = true, Priority = System.Threading.ThreadPriority.AboveNormal }.Start();
                }

                Logger.Log($"[KitBoot] Disparo concluído: {scheduledCount} aplicativo(s) enviado(s) para inicialização em paralelo.");
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        public static (bool Success, string Message) UpdateStartupArgs(string appName, string newFullCommand)
        {
            try
            {
                var startupApp = GetStartupAppsWithDetails(true).FirstOrDefault(a => a.Name.Equals(appName, StringComparison.OrdinalIgnoreCase));
                if (startupApp == null) return (false, "Aplicativo não encontrado.");

                ExtractCommandParts(newFullCommand, out string? exePath, out string? args);

                if (startupApp.Location.StartsWith("HK"))
                {
                    RegistryKey baseKey = startupApp.Location.StartsWith("HKLM") ? Registry.LocalMachine : Registry.CurrentUser;
                    string subKeyPath = startupApp.Location.Substring(startupApp.Location.IndexOf('\\') + 1);
                    using var key = baseKey.OpenSubKey(subKeyPath, true);
                    if (key != null)
                    {
                        key.SetValue(appName, newFullCommand);
                        return (true, $"Argumentos atualizados para '{appName}'.");
                    }
                    return (false, "Não foi possível acessar o registro.");
                }
                else if (startupApp.Location.Contains("Agendador"))
                {
                    using (var ts = new TaskService())
                    {
                        var task = ts.RootFolder.Tasks.FirstOrDefault(t => t.Name.Contains(appName) && t.Name.StartsWith("KitLUGIA_"));
                        if (task != null)
                        {
                            task.Definition.Actions.Clear();
                            task.Definition.Actions.Add(new ExecAction(exePath, args, Path.GetDirectoryName(exePath) ?? ""));
                            task.RegisterChanges();
                            return (true, $"Argumentos atualizados para '{appName}'.");
                        }
                    }
                    return (false, "Tarefa agendada não encontrada.");
                }
                else if (startupApp.Location.Contains("\\Startup") || startupApp.Location.Contains("\\Start Menu"))
                {
                    string shortcutPath = System.IO.Path.Combine(startupApp.Location, appName + ".lnk");
                    bool ok = CreateShortcut(shortcutPath, exePath ?? newFullCommand, args ?? "", appName, System.IO.Path.GetDirectoryName(exePath ?? newFullCommand) ?? "");
                    return (ok, ok ? $"Atalho '{appName}' atualizado com novos argumentos." : $"Erro ao atualizar atalho '{appName}'.");
                }
                else if (startupApp.Location.Contains("KitLugia") || startupApp.Location.Contains("Turbo Boot"))
                {
                    using var key = Registry.CurrentUser.CreateSubKey(@"Software\KitLugia\StartupApps");
                    if (key != null)
                    {
                    key.SetValue(appName, newFullCommand);
                    return (true, $"Argumentos atualizados para '{appName}' (Turbo Boot).");
                    }
                }

                return (false, "Tipo de inicialização não reconhecido.");
            }
            catch (Exception ex)
            {
                return (false, $"Erro ao atualizar argumentos: {ex.Message}");
            }
        }

        #endregion

        private const string RemovedAppsBackupKey = @"Software\KitLugia\RemovedApps";

        private static string GetRunBackupPrefix(string valueName, string hive, string path)
        {
            string identity = $"{hive.ToUpperInvariant()}\0{path.ToUpperInvariant()}\0{valueName.ToUpperInvariant()}";
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
            return $"{valueName}__Run_{hash}";
        }

        private static void BackupStartupItem(StartupAppDetails app)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RemovedAppsBackupKey);
                if (key != null)
                {
                    string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    key.SetValue(app.Name + "__Command", app.FullCommand ?? "");
                    key.SetValue(app.Name + "__Location", app.Location ?? "");
                    key.SetValue(app.Name + "__Timestamp", timestamp);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
        }

        public static string GetRemovedAppCommand(string appName)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                return key?.GetValue(appName + "__Command")?.ToString() ?? "";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return ""; }
        }

        public static string GetRemovedAppLocation(string appName)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey);
                return key?.GetValue(appName + "__Location")?.ToString() ?? "";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return ""; }
        }

        public static (bool Success, string Message) RestoreRemovedItem(string appName)
        {
            try
            {
                string command = GetRemovedAppCommand(appName);
                string location = GetRemovedAppLocation(appName);
                if (string.IsNullOrEmpty(command)) return (false, "Nenhum backup encontrado para este app.");

                ExtractCommandParts(command, out string? exePath, out string? args);
                if (string.IsNullOrEmpty(exePath)) return (false, "Comando inválido no backup.");

                if (location.Contains("\\Startup") || location.Contains("\\Start Menu"))
                {
                    string startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                    string shortcutPath = Path.Combine(startupFolder, appName + ".lnk");
                    CreateShortcut(shortcutPath, exePath, args ?? "", appName, Path.GetDirectoryName(exePath) ?? "");
                }
                else if (location.StartsWith("HK"))
                {
                    RegistryKey baseKey = location.StartsWith("HKLM") ? Registry.LocalMachine : Registry.CurrentUser;
                    string subKeyPath;
                    if (location.StartsWith("HKLM\\WOW6432Node", StringComparison.OrdinalIgnoreCase))
                        subKeyPath = location.Substring("HKLM\\WOW6432Node\\".Length);
                    else
                        subKeyPath = location.Substring(location.IndexOf('\\') + 1);
                    using var key = baseKey.OpenSubKey(subKeyPath, true);
                    if (key != null) key.SetValue(appName, command);
                }

                // Clean backup
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RemovedAppsBackupKey, true);
                    if (key != null)
                    {
                        key.DeleteValue(appName + "__Command", false);
                        key.DeleteValue(appName + "__Location", false);
                        key.DeleteValue(appName + "__Timestamp", false);
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                InvalidateCache();
                return (true, $"'{appName}' restaurado para inicialização.");
            }
            catch (Exception ex) { return (false, $"Erro ao restaurar: {ex.Message}"); }
        }

        public static bool CreateShortcut(string shortcutPath, string targetPath, string arguments, string description, string workingDirectory)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null) return false;
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.TargetPath = targetPath;
                shortcut.Arguments = arguments ?? "";
                shortcut.Description = description ?? "";
                shortcut.WorkingDirectory = workingDirectory ?? "";
                shortcut.Save();
                return true;
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return false; }
        }

        private static void CleanStartupApprovedForRegistry(StartupAppDetails app, string valueName, string registryPath, RegistryKey baseKey)
        {
            try
            {
                bool isWow64 = registryPath.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
                bool isRunOnce = registryPath.Contains("Once", StringComparison.OrdinalIgnoreCase);
                string approvedPath = $"{StartupApprovedRoot}\\{ApprovedSubKeyLeaf(registryPath, isWow64, isRunOnce)}";
                using var approvedKey = baseKey.OpenSubKey(approvedPath, writable: true);
                approvedKey?.DeleteValue(valueName, false);
            }
            catch (Exception ex) { Logger.LogWarning("StartupManager", $"Falha ao limpar StartupApproved da origem exata '{app.Location}': {ex.Message}"); }
        }

        private static void CleanStartupApprovedForFolder(StartupAppDetails app)
        {
            try
            {
                string commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup).TrimEnd('\\');
                bool common = string.Equals((app.Location ?? "").TrimEnd('\\'), commonStartup, StringComparison.OrdinalIgnoreCase);
                RegistryKey baseKey = common ? Registry.LocalMachine : Registry.CurrentUser;
                using var approvedKey = baseKey.OpenSubKey($"{StartupApprovedRoot}\\StartupFolder", writable: true);
                approvedKey?.DeleteValue(app.Name, false);
                approvedKey?.DeleteValue(app.Name + ".lnk", false);
            }
            catch (Exception ex) { Logger.LogWarning("StartupManager", $"Falha ao limpar StartupApproved da pasta '{app.Location}': {ex.Message}"); }
        }

        #region Helpers

    public static void ExtractCommandParts(string commandLine, out string? path, out string? args)
    {
        path = null; args = "";
        if (string.IsNullOrWhiteSpace(commandLine)) return;
        commandLine = Environment.ExpandEnvironmentVariables(commandLine.Trim());

        // Colapsa aspas duplicadas no inicio (""C:\...): ExecAction.Path de algumas
        // tarefas ja vem entre aspas e a montagem antiga adicionava outro par. Sem isso
        // o parse abaixo lia string vazia entre as duas primeiras aspas e a tarefa era
        // descartada (foi assim que o Process Lasso sumiu da lista).
        while (commandLine.Length >= 2 && commandLine[0] == '"' && commandLine[1] == '"')
            commandLine = commandLine.Substring(1).TrimStart();
        while (commandLine.Length >= 2 && commandLine[commandLine.Length - 1] == '"' && commandLine[commandLine.Length - 2] == '"')
            commandLine = commandLine.Substring(0, commandLine.Length - 1).TrimEnd();

        if (commandLine.StartsWith("\""))
        {
            int endQuote = commandLine.IndexOf('"', 1);
            if (endQuote > 0)
            {
                path = commandLine.Substring(1, endQuote - 1);
                if (string.IsNullOrEmpty(path))
                {
                    // Aspas vazias na frente (comando malformado): remove e tenta sem aspas.
                    commandLine = commandLine.Substring(endQuote + 1).Trim();
                    if (string.IsNullOrEmpty(commandLine)) return;
                }
                else
                {
                    if (endQuote < commandLine.Length - 1) args = commandLine.Substring(endQuote + 1).Trim();
                    if (!string.IsNullOrEmpty(path) && !path.Contains(".") && args == "")
                    {
                        path = commandLine;
                    }
                    return;
                }
            }
        }

        int exeIndex = -1;
        string foundExt = "";
        string[] knownExtensions = { ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".jar", ".lnk", ".url", ".ink", ".scr", ".pif", ".msi", ".wsf", ".py", ".pl", ".rb" };

        foreach (var ext in knownExtensions)
        {
            int idx = commandLine.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                int endOfExt = idx + ext.Length;
                if (endOfExt >= commandLine.Length || commandLine[endOfExt] == ' ' || commandLine[endOfExt] == '"' || commandLine[endOfExt] == '\t')
                {
                    if (exeIndex < 0 || endOfExt > exeIndex + foundExt.Length)
                    {
                        exeIndex = idx;
                        foundExt = ext;
                    }
                }
            }
        }

        if (exeIndex > 0)
        {
            path = commandLine.Substring(0, exeIndex + foundExt.Length).Trim();
            if (commandLine.Length > exeIndex + foundExt.Length)
            {
                string rest = commandLine.Substring(exeIndex + foundExt.Length).Trim();
                args = rest;
            }
            return;
        }

        // Fallback: verifica se é um caminho sem extensão (Windows auto-adiciona .exe)
        int firstSpace = commandLine.IndexOf(' ');
        if (firstSpace > 0)
        {
            string candidate = commandLine.Substring(0, firstSpace);
            if (candidate.Contains("\\") || candidate.Contains("/"))
            {
                path = candidate;
                args = commandLine.Substring(firstSpace + 1).Trim();
                return;
            }
            if (candidate.Contains("."))
            {
                path = candidate;
                args = commandLine.Substring(firstSpace + 1).Trim();
                return;
            }
        }
        else if (commandLine.Contains("\\") || commandLine.Contains("/"))
        {
            path = commandLine;
            return;
        }

        path = commandLine;
    }

        private static string GetFileNameFromCommandLine(string commandLine)
        {
            ExtractCommandParts(commandLine, out string? path, out _);
            return string.IsNullOrEmpty(path) ? commandLine : Path.GetFileName(path);
        }

        private static string GetCommandLineFromShortcut(string shortcutPath)
        {
            string ext = Path.GetExtension(shortcutPath);
            bool isShortcut = ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                           || ext.Equals(".ink", StringComparison.OrdinalIgnoreCase)
                           || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                           || ext.Equals(".pif", StringComparison.OrdinalIgnoreCase);
            if (!isShortcut) return $"\"{shortcutPath}\"";

            try
            {
                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return $"\"{shortcutPath}\"";
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                string target = shortcut.TargetPath ?? "";
                string args = shortcut.Arguments ?? "";
                if (!string.IsNullOrEmpty(target))
                    return $"\"{target}\" {args}".Trim();
                return $"\"{shortcutPath}\"";
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); return $"\"{shortcutPath}\""; }
        }

        private static HashSet<string> GetElevatedTaskExecutablePaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var ts = new TaskService())
                {
                    // Varre a raiz E as subpastas: tarefas elevadas de terceiros (ex: Process
                    // Lasso) vivem na raiz, mas nada impede outra em subpasta. O path e
                    // normalizado sem aspas porque a comparacao e contra o exePath ja limpo
                    // do ExtractCommandParts (antes o path com aspas nunca casava).
                    void Scan(Microsoft.Win32.TaskScheduler.TaskFolder folder)
                    {
                        foreach (var task in folder.Tasks)
                        {
                            try
                            {
                                bool hasStartupTrigger = task.Definition.Triggers.Any(t =>
                                    t is LogonTrigger || t is BootTrigger || t is SessionStateChangeTrigger);
                                if (task.Enabled && hasStartupTrigger
                                    && task.Definition.Actions.OfType<ExecAction>().FirstOrDefault() is ExecAction action)
                                {
                                    bool isElevated = task.Name.StartsWith("KitLUGIA_Elevated_") ||
                                                       task.Definition.Principal.RunLevel == TaskRunLevel.Highest;
                                    if (isElevated)
                                    {
                                        string clean = (action.Path ?? "").Trim().Trim('"', ' ', '\t');
                                        if (!string.IsNullOrEmpty(clean)) paths.Add(clean);
                                    }
                                }
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                        foreach (var sf in folder.SubFolders)
                        {
                            try { Scan(sf); } catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                        }
                    }
                    Scan(ts.RootFolder);
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            return paths;
        }

        #endregion

        #region Advanced Startup Locations (Winlogon, AppInit, BHO, BootExecute)

        public static List<StartupAppDetails> GetWinlogonItems()
        {
            var items = new List<StartupAppDetails>();
            string[] keys = {
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Winlogon"
            };

            foreach (var regPath in keys)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(regPath);
                    if (key == null) continue;

                    string shell = key.GetValue("Shell") as string ?? "";
                    string userinit = key.GetValue("Userinit") as string ?? "";
                    string vmApplet = key.GetValue("AppSetup") as string ?? "";

                    if (!string.IsNullOrEmpty(shell) && !shell.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                        items.Add(new StartupAppDetails($"Winlogon Shell ({regPath})", shell, $"{regPath}\\Shell", StartupStatus.Enabled));

                    if (!string.IsNullOrEmpty(userinit))
                    {
                        var parts = userinit.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                        foreach (var part in parts)
                        {
                            if (!part.Contains("userinit.exe", StringComparison.OrdinalIgnoreCase))
                                items.Add(new StartupAppDetails($"Userinit ({Path.GetFileName(part)})", part, $"{regPath}\\Userinit", StartupStatus.Enabled));
                        }
                    }

                    if (!string.IsNullOrEmpty(vmApplet))
                        items.Add(new StartupAppDetails($"AppSetup ({regPath})", vmApplet, $"{regPath}\\AppSetup", StartupStatus.Enabled));
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return items;
        }

        public static List<StartupAppDetails> GetAppInitDlls()
        {
            var items = new List<StartupAppDetails>();
            string[] keys = {
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows"
            };

            foreach (var regPath in keys)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(regPath);
                    if (key == null) continue;

                    string dlls = key.GetValue("AppInit_DLLs") as string ?? "";
                    object? loadFlag = key.GetValue("LoadAppInit_DLLs");

                    bool isEnabled = loadFlag != null && loadFlag.ToString() == "1";

                    if (!string.IsNullOrEmpty(dlls))
                    {
                        var parts = dlls.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var dll in parts)
                        {
                            string name = $"AppInit_DLL: {Path.GetFileName(dll)}";
                            string status = isEnabled ? "Ativo" : "Inativo (LoadAppInit=0)";
                            items.Add(new StartupAppDetails(name, dll, $"{regPath}\\AppInit_DLLs",
                                isEnabled ? StartupStatus.Enabled : StartupStatus.Disabled));
                        }
                    }

                    if (isEnabled && string.IsNullOrEmpty(dlls))
                    {
                        items.Add(new StartupAppDetails("AppInit_DLLs (habilitado, vazio)", "",
                            $"{regPath}\\AppInit_DLLs", StartupStatus.Enabled));
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return items;
        }

        public static List<StartupAppDetails> GetBHOItems()
        {
            var items = new List<StartupAppDetails>();
            string[] bhoPaths = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects",
                @"SOFTWARE\Microsoft\Internet Explorer\Extensions"
            };

            foreach (var bhoPath in bhoPaths)
            {
                try
                {
                    using var baseKey = Registry.LocalMachine.OpenSubKey(bhoPath);
                    if (baseKey == null) continue;

                    foreach (var sub in baseKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var subKey = baseKey.OpenSubKey(sub);
                            if (subKey == null) continue;

                            string name = subKey.GetValue("Name") as string
                                          ?? subKey.GetValue("ButtonText") as string
                                          ?? $"BHO {{{sub}}}";
                            string clsid = subKey.GetValue("CLSID") as string
                                           ?? subKey.GetValue("CLSID") as string ?? sub;

                            // Try to get the InProcServer32 from the CLSID
                            try
                            {
                                using var clsidKey = Registry.ClassesRoot.OpenSubKey($"CLSID\\{clsid}\\InProcServer32");
                                if (clsidKey != null)
                                {
                                    string dllPath = clsidKey.GetValue(null) as string ?? "";
                                    items.Add(new StartupAppDetails($"BHO: {name}", dllPath, bhoPath, StartupStatus.Enabled));
                                    continue;
                                }
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                            items.Add(new StartupAppDetails($"BHO: {name}", clsid, bhoPath, StartupStatus.Enabled));
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return items;
        }

        public static List<StartupAppDetails> GetBootExecuteItems()
        {
            var items = new List<StartupAppDetails>();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Session Manager");
                if (key == null) return items;

                object? bootExec = key.GetValue("BootExecute");
                object? setupExec = key.GetValue("SetupExecute");
                object? exec = key.GetValue("Execute");
                object? pnpExec = key.GetValue("PnPMajorDeviceInit");

                if (bootExec is string[] bootArr)
                {
                    foreach (var cmd in bootArr)
                    {
                        string trimmed = cmd.Trim().Trim('*');
                        if (!string.IsNullOrEmpty(trimmed))
                            items.Add(new StartupAppDetails("BootExecute", trimmed,
                                @"HKLM\SYSTEM\...\Session Manager\BootExecute", StartupStatus.Enabled));
                    }
                }
                else if (bootExec is string bootStr && !string.IsNullOrEmpty(bootStr))
                {
                    items.Add(new StartupAppDetails("BootExecute", bootStr,
                        @"HKLM\SYSTEM\...\Session Manager\BootExecute", StartupStatus.Enabled));
                }

                if (setupExec is string[] setupArr)
                {
                    foreach (var cmd in setupArr)
                    {
                        string trimmed = cmd.Trim().Trim('*');
                        if (!string.IsNullOrEmpty(trimmed))
                            items.Add(new StartupAppDetails("SetupExecute", trimmed,
                                @"HKLM\SYSTEM\...\Session Manager\SetupExecute", StartupStatus.Enabled));
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return items;
        }

        public static List<StartupAppDetails> GetKnownDllsItems()
        {
            var items = new List<StartupAppDetails>();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs");
                if (key == null) return items;

                foreach (var name in key.GetValueNames())
                {
                    string dll = key.GetValue(name) as string ?? "";
                    if (!string.IsNullOrEmpty(dll))
                        items.Add(new StartupAppDetails($"KnownDLL: {name}", dll,
                            @"HKLM\SYSTEM\...\Session Manager\KnownDLLs", StartupStatus.Enabled));
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return items;
        }

        public static List<StartupAppDetails> GetShellServiceObjectDelayLoad()
        {
            var items = new List<StartupAppDetails>();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Session Manager\ShellServiceObjectDelayLoad");
                if (key == null) return items;

                foreach (var name in key.GetValueNames())
                {
                    string val = key.GetValue(name) as string ?? "";
                    if (!string.IsNullOrEmpty(val))
                    {
                        // Try to resolve CLSID to friendly name
                        string displayName = val;
                        try
                        {
                            using var clsidKey = Registry.ClassesRoot.OpenSubKey($"CLSID\\{val}");
                            if (clsidKey != null)
                            {
                                string friendlyName = clsidKey.GetValue(null) as string ?? "";
                                if (!string.IsNullOrEmpty(friendlyName))
                                    displayName = $"{friendlyName} ({val})";
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                        items.Add(new StartupAppDetails($"SSODL: {name}",
                            displayName,
                            @"HKLM\SYSTEM\...\Session Manager\ShellServiceObjectDelayLoad",
                            StartupStatus.Enabled));
                    }
                }
            }
            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

            return items;
        }

        public static List<StartupAppDetails> GetShellExecuteHooks()
        {
            var items = new List<StartupAppDetails>();
            string[] paths = {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellExecuteHooks",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\ShellExecuteHooks"
            };

            foreach (var regPath in paths)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(regPath);
                    if (key == null) continue;

                    foreach (var clsid in key.GetValueNames())
                    {
                        string val = key.GetValue(clsid) as string ?? "";
                        if (string.IsNullOrEmpty(val)) continue;

                        // Try to resolve CLSID to friendly name
                        string displayName = val;
                        try
                        {
                            using var clsidKey = Registry.ClassesRoot.OpenSubKey($"CLSID\\{clsid}");
                            if (clsidKey != null)
                            {
                                string friendlyName = clsidKey.GetValue(null) as string ?? "";
                                if (!string.IsNullOrEmpty(friendlyName))
                                    displayName = $"{friendlyName} ({clsid})";
                            }
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                        items.Add(new StartupAppDetails($"ShellExecHook: {displayName}", val,
                            regPath, StartupStatus.Enabled));
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return items;
        }

        public static List<StartupAppDetails> GetContextMenuHandlers()
        {
            var items = new List<StartupAppDetails>();
            string[] basePaths =
            {
                @"SOFTWARE\Classes\*\shellex\ContextMenuHandlers",
                @"SOFTWARE\Classes\AllFileSystemObjects\shellex\ContextMenuHandlers",
                @"SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers",
                @"SOFTWARE\Classes\Directory\Background\shellex\ContextMenuHandlers",
                @"SOFTWARE\Classes\Drive\shellex\ContextMenuHandlers",
                @"SOFTWARE\Classes\Folder\shellex\ContextMenuHandlers",
                @"SOFTWARE\WOW6432Node\Classes\*\shellex\ContextMenuHandlers",
                @"SOFTWARE\WOW6432Node\Classes\Directory\shellex\ContextMenuHandlers",
                @"SOFTWARE\WOW6432Node\Classes\Directory\Background\shellex\ContextMenuHandlers",
                @"SOFTWARE\WOW6432Node\Classes\Drive\shellex\ContextMenuHandlers",
                @"SOFTWARE\WOW6432Node\Classes\Folder\shellex\ContextMenuHandlers"
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var regPath in basePaths)
            {
                try
                {
                    using var baseKey = Registry.LocalMachine.OpenSubKey(regPath);
                    if (baseKey == null) continue;

                    foreach (var sub in baseKey.GetSubKeyNames())
                    {
                        if (!seen.Add(sub)) continue;

                        try
                        {
                            using var subKey = baseKey.OpenSubKey(sub);
                            if (subKey == null) continue;

                            string clsid = subKey.GetValue(null) as string ?? sub;

                            // Try to resolve CLSID to friendly name
                            string displayName = clsid;
                            try
                            {
                                using var clsidKey = Registry.ClassesRoot.OpenSubKey($"CLSID\\{clsid}");
                                if (clsidKey != null)
                                {
                                    string friendlyName = clsidKey.GetValue(null) as string ?? "";
                                    if (!string.IsNullOrEmpty(friendlyName))
                                        displayName = $"{friendlyName} ({clsid})";
                                }
                            }
                            catch { Logger.LogWarning("Unknown", "Exception suppressed"); }

                            items.Add(new StartupAppDetails($"ContextMenu: {sub}",
                                displayName,
                                regPath, StartupStatus.Enabled));
                        }
                        catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
                    }
                }
                catch { Logger.LogWarning("Unknown", "Exception suppressed"); }
            }

            return items;
        }

        #endregion

        #region Auto-Updater Integration
        
        private static void CheckRegistryRun(string exePath)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null)
                    {
                        Logger.Log("❌ Não foi possível acessar o registro Run");
                        return;
                    }

                    var rawValue = key.GetValue("KitLugia") as string;
                    string expectedValue = $"\"{exePath}\" --tray";

                    if (string.IsNullOrEmpty(rawValue))
                    {
                        Logger.Log("❌ Nenhuma entrada no registro Run encontrada");
                        return;
                    }

                    // Extrai o caminho do executável do valor (com ou sem aspas)
                    string existingPath = rawValue.Trim();
                    if (existingPath.StartsWith("\""))
                    {
                        int endQuote = existingPath.IndexOf('"', 1);
                        existingPath = endQuote > 0 ? existingPath.Substring(1, endQuote - 1) : exePath;
                    }
                    else
                    {
                        // Valor sem aspas — pega até o primeiro espaço
                        int firstSpace = existingPath.IndexOf(' ');
                        if (firstSpace > 0) existingPath = existingPath.Substring(0, firstSpace);
                    }

                    if (string.IsNullOrEmpty(existingPath))
                    {
                        Logger.Log("⚠️ Valor do registro Run inválido, ignorando...");
                        return;
                    }

                    if (!File.Exists(existingPath))
                    {
                        Logger.Log($"⚠️ Entrada no registro Run aponta para arquivo inexistente: {existingPath}");
                        return;
                    }

                    if (!string.Equals(existingPath, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Log($"⚠️ Entrada no registro Run aponta para versão antiga: {existingPath}");
                        return;
                    }

                    if (rawValue != expectedValue)
                    {
                        Logger.Log("⚠️ Corrigindo entrada no registro Run (caminho sem aspas ou sem --tray)...");
                        key.SetValue("KitLugia", expectedValue);
                        Logger.Log("✅ Entrada no registro Run corrigida");
                        return;
                    }

                    Logger.Log("✅ Entrada no registro Run está correta");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"❌ Erro ao verificar registro Run: {ex.Message}");
            }
        }
        
        private static void CheckTaskScheduler(string exePath)
        {
            try
            {
                using (var ts = new TaskService())
                {
                    var task = ts.GetTask("KitLugia");
                    
                    if (task == null)
                    {
                        Logger.Log("ℹ️ Nenhuma tarefa agendada encontrada (o TrayIcon criará se necessário)");
                        return;
                    }

                    var execAction = task.Definition.Actions.FirstOrDefault() as ExecAction;
                    string? taskPath = execAction?.Path;

                    if (string.IsNullOrEmpty(taskPath) || !string.Equals(taskPath, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Log($"⚠️ Tarefa agendada aponta para: {taskPath ?? "(vazio)"}");
                        Logger.Log("🔧 Atualizando tarefa agendada...");

                        task.Definition.Actions.Clear();
                        task.Definition.Actions.Add(new ExecAction(exePath, "--tray", Path.GetDirectoryName(exePath) ?? ""));
                        task.RegisterChanges();

                        Logger.Log("✅ Tarefa agendada atualizada");
                    }
                    else
                    {
                        Logger.Log("✅ Tarefa agendada está correta");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"❌ Erro ao verificar Task Scheduler: {ex.Message}");
            }
        }
        
        private static void CheckStartupFolder(string exePath)
        {
            try
            {
                var startupPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                var shortcutPath = Path.Combine(startupPath, "KitLugia.lnk");
                
                if (!File.Exists(shortcutPath))
                {
                    Logger.Log("❌ Nenhum atalho na pasta Startup encontrado");
                    Logger.Log("ℹ️ O KitLugia usa Registry Run e Task Scheduler para inicialização");
                }
                else
                {
                    Logger.Log("✅ Atalho na pasta Startup encontrado");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"❌ Erro ao verificar pasta Startup: {ex.Message}");
            }
        }

        #endregion
    }
}
