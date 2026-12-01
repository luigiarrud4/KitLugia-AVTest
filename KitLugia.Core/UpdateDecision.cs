using System;
using System.Text.RegularExpressions;

namespace KitLugia.Core
{
    /// <summary>
    /// Estados possíveis da checagem de atualização da UpdatePage.
    /// </summary>
    public enum UpdateState
    {
        /// <summary>Existe release mais nova que o build instalado.</summary>
        Atualizar,
        /// <summary>Mesma versão da release mais recente.</summary>
        Atualizado,
        /// <summary>O build local é mais novo que a última release publicada (build de teste).</summary>
        LocalMaisNovo,
        /// <summary>Mesma versão, mas a release publicada é bem posterior ao build instalado.</summary>
        ReleasePosteriorAoBuild,
        /// <summary>A tag da release não tem versão reconhecível.</summary>
        TagIlegivel
    }

    /// <summary>Resultado da avaliação: o que dizer na tela e o que habilitar.</summary>
    public sealed class UpdateDecision
    {
        public UpdateState Estado { get; init; }
        public string Mensagem { get; init; } = "";
        public bool HabilitaAtualizar { get; init; }
        public bool HabilitaReinstalar { get; init; }
        public bool MostraLinkManual { get; init; }

        /// <summary>Tolerância entre a data do build e a da release antes de desconfiar do build.</summary>
        public static readonly TimeSpan ToleranciaBuild = TimeSpan.FromHours(6);

        /// <summary>
        /// Nivela versões de 3 e de 4 partes. A assembly costuma ser 2.0.66.0 (revisão 0) e a
        /// tag do GitHub 2.0.66 (revisão -1); para o Version do .NET a revisão -1 é MENOR que 0,
        /// então a mesma versão aparecia como "local mais novo que a release" — e, mal
        /// comparada, dava para concluir "já está atualizado" num build antigo.
        /// </summary>
        public static Version Normalizar(Version v) =>
            new(v.Major, v.Minor, v.Build < 0 ? 0 : v.Build, v.Revision < 0 ? 0 : v.Revision);

        /// <summary>
        /// Extrai X.Y.Z de uma tag ("v2.0.66", "2.0.65", "KitLugia v2.0.66", "Release v2.0.66").
        /// Devolve null quando não há versão reconhecível — nunca um valor inventado: era o
        /// fallback "1.0.0" que fazia a página anunciar "já está atualizado" para qualquer build.
        /// </summary>
        public static Version? ParseTag(string? tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;

            var limpa = tag.Trim();
            if (limpa.StartsWith("KitLugia ", StringComparison.OrdinalIgnoreCase)) limpa = limpa.Substring(9);
            if (limpa.StartsWith("Release v", StringComparison.OrdinalIgnoreCase)) limpa = limpa.Substring(9);
            else if (limpa.StartsWith("v", StringComparison.OrdinalIgnoreCase)) limpa = limpa.Substring(1);

            foreach (var sufixo in new[] { " Bugfix", " Release", " Beta", " Alpha", " Stable", " -", " " })
            {
                int i = limpa.IndexOf(sufixo, StringComparison.OrdinalIgnoreCase);
                if (i > 0) limpa = limpa.Substring(0, i);
            }
            limpa = limpa.Trim();

            // 4 partes primeiro ("2.0.66.1"): se fosse pelo regex de 3, a revisão era descartada
            // e uma release 2.0.66.1 virava 2.0.66 — "já está atualizado" com a .1 na frente.
            if (Version.TryParse(limpa, out var direto)) return direto;

            var m = Regex.Match(limpa, @"^\d+\.\d+\.\d+");
            if (m.Success) return Version.TryParse(m.Value, out var v3) ? v3 : null;

            m = Regex.Match(limpa, @"^\d+\.\d+");
            if (m.Success) return Version.TryParse(m.Value + ".0", out var v2) ? v2 : null;

            return null;
        }

        /// <summary>
        /// Decide o estado da atualização. Pura (sem UI/rede) para poder ser testada:
        /// ver <c>tests/UpdateProbe</c>.
        /// </summary>
        /// <param name="local">Versão da assembly que está rodando.</param>
        /// <param name="tag">Tag da release mais recente, como veio da API.</param>
        /// <param name="dataBuild">Data do build instalado (LastWriteTime do exe). Null se desconhecida.</param>
        /// <param name="dataRelease">Data de publicação da release (hora local). Null se desconhecida.</param>
        /// <param name="nomeRelease">Nome amigável da release ("KitLugia v2.0.66").</param>
        public static UpdateDecision Avaliar(Version local, string? tag, DateTime? dataBuild,
                                             DateTime? dataRelease, string? nomeRelease = null)
        {
            var latest = ParseTag(tag);
            var localN = Normalizar(local);
            var local3 = localN.ToString(3);

            if (latest == null)
            {
                return new UpdateDecision
                {
                    Estado = UpdateState.TagIlegivel,
                    Mensagem = $"⚠️ Não consegui ler a versão da release ('{tag}'). Baixe manualmente.",
                    HabilitaAtualizar = false,
                    MostraLinkManual = true
                };
            }

            var latestN = Normalizar(latest);
            var dataRel = dataRelease is { } r && r.Year > 2000 ? r : (DateTime?)null;
            var dataBld = dataBuild is { } b && b.Year > 2000 ? b : (DateTime?)null;

            if (latestN > localN)
            {
                return new UpdateDecision
                {
                    Estado = UpdateState.Atualizar,
                    Mensagem = $"🚀 Atualização disponível: {nomeRelease ?? tag} (você tem v{local3})",
                    HabilitaAtualizar = true,
                    MostraLinkManual = true
                };
            }

            if (latestN < localN)
            {
                return new UpdateDecision
                {
                    Estado = UpdateState.LocalMaisNovo,
                    Mensagem = $"🔧 Seu build (v{local3}) é mais novo que a release publicada ({tag}).",
                    HabilitaAtualizar = false,
                    MostraLinkManual = true
                };
            }

            // Versões iguais: a data do build é a segunda opinião. Se a release foi publicada
            // muito depois do build instalado, o arquivo em disco provavelmente não é o dessa
            // release (xcopy parcial / exe antigo) — avisar é melhor que dizer "atualizado".
            if (dataRel.HasValue && dataBld.HasValue && dataRel.Value > dataBld.Value.Add(ToleranciaBuild))
            {
                return new UpdateDecision
                {
                    Estado = UpdateState.ReleasePosteriorAoBuild,
                    Mensagem = $"⚠️ Versão igual (v{local3}), mas a release de {dataRel:dd/MM/yyyy HH:mm} é mais nova " +
                               $"que seu build de {dataBld:dd/MM/yyyy HH:mm}. Se a última atualização falhou, use Reinstalar.",
                    HabilitaAtualizar = false,
                    HabilitaReinstalar = true,
                    MostraLinkManual = true
                };
            }

            return new UpdateDecision
            {
                Estado = UpdateState.Atualizado,
                Mensagem = $"✅ KitLugia está atualizado! (v{latestN.ToString(3)}" +
                           (dataRel.HasValue ? $", release de {dataRel:dd/MM/yy}" : "") + ")",
                HabilitaAtualizar = false,
                HabilitaReinstalar = true,
                MostraLinkManual = false
            };
        }
    }
}
