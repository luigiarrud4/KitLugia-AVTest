using System;
using System.Diagnostics;

namespace KitLugia.Core
{
    public static class ProcessRunner
    {
        public static (int ExitCode, string Output, string Error) Run(string fileName, string arguments, int timeoutMs = 5000)
        {
            if (timeoutMs <= 0)
                return (-1, "", "Timeout deve ser maior que zero.");

            try
            {
                // Encoding OEM (cp850/cp437/65001): ferramentas nativas emitem OEM;
 // ler como UTF-8 fixo gerava mojibake ("[SC] ChangeServiceConfig XITO").
                var oem = SystemUtils.GetOemEncoding();
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = fileName,
                        Arguments = arguments,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = oem,
                        StandardErrorEncoding = oem
                    }
                };
                
                process.Start();

                // Os DOIS streams precisam ser drenados em paralelo: ler um até o fim antes do
                // outro esbarra no limite do pipe (~4 KB) do stream ainda não lido - o processo
                // bloqueia escrevendo e o ReadToEnd do outro lado nunca retorna (deadlock).
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                if (process.WaitForExit(timeoutMs))
                {
                    // Mesmo depois de o processo principal sair, um filho pode ter
                    // herdado stdout/stderr e manter os pipes abertos. Nunca esperar
                    // indefinidamente por ReadToEndAsync nesse caso.
                    if (!Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2)))
                    {
                        Logger.Log($"[PROCESS] Processo terminou, mas os pipes continuaram abertos: {fileName} {arguments}");
                        return (process.ExitCode, "", "Processo terminou, mas os streams de saída não foram encerrados.");
                    }
                    return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
                }
                else
                {
                    bool exited = false;
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        exited = process.WaitForExit(5000);
                    }
                    catch (Exception killEx)
                    {
                        Logger.Log($"[PROCESS] Falha ao encerrar processo após timeout: {killEx.Message}");
                    }

                    // O processo pode ter saído entre WaitForExit(timeout) e Kill;
                    // nesse caso Kill lança, mas o encerramento ainda foi concluído.
                    if (!exited)
                    {
                        try { exited = process.WaitForExit(5000); }
                        catch (Exception waitEx) { Logger.Log($"[PROCESS] Falha ao confirmar encerramento após timeout: {waitEx.Message}"); }
                    }

                    // Kill pode falhar (ACL/processo protegido) ou o processo pode
                    // ignorar o encerramento. Não transformar um timeout em bloqueio
                    // infinito esperando o processo ou os pipes.
                    if (!exited)
                    {
                        Logger.Log($"[PROCESS] Processo ainda ativo após tentativa de encerramento: {fileName} {arguments}");
                        return (-1, "", "Timeout; não foi possível confirmar o encerramento do processo.");
                    }

                    // Observa as tarefas de leitura depois do encerramento para não deixar
                    // leitores/handles pendurados quando o processo filho fecha os pipes.
                    try { Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2)); } catch { }
                    Logger.Log($"[PROCESS] Timeout ao executar: {fileName} {arguments}");
                    return (-1, "", "Timeout");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[PROCESS] Erro ao executar {fileName}: {ex.Message}");
                return (-1, "", ex.Message);
            }
        }
    }
}
