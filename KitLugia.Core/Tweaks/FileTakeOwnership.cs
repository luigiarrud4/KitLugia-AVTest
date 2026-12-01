using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Security.AccessControl;
using System.Security.Principal;

namespace KitLugia.Core;

/// <summary>
/// Take Ownership de ARQUIVOS/PASTAS nativo — sem spawn de cmd/PowerShell.
/// Usa SeTakeOwnershipPrivilege via P/Invoke (mesma técnica do RegistryOwnership)
/// + .NET FileSystemSecurity para setar owner e permissões in-process.
/// Muito mais rápido que takeown.exe + icacls.exe (que abrem 2 processos por item).
///
/// PROVA-DE-TUDO (sessão 03/09):
/// - Probe nativo (GetFileAttributesW): distingue "não existe" de "existe mas acesso
///   negado" — o .NET Directory.Exists/File.Exists retorna FALSE em caminhos negados
///   (ex: C:\Windows.old inteiro é TrustedInstaller) e o Kit dizia "Caminho não encontrado".
/// - BFS pai→filho: dono da PASTA antes dos filhos — cada nível destrava o acesso do
///   próximo (árvores totalmente negadas funcionam).
/// - Skip de reparse points (junctions/symlinks): evita loop infinito em
///   C:\Windows.old\Documents and Settings → C:\Users.
/// - Arquivos/pastas negados usam SetNamedSecurityInfo para alterar somente o owner;
///   a DACL é preservada quando não pode ser lida, e a falha parcial é reportada.
/// - Fallback clássico takeown.exe + icacls existe apenas para chamadas com opt-in
///   explícito, pois /grant recursivo altera DACLs da árvore inteira.
/// </summary>
public static class FileTakeOwnership
{
    // ───────── P/Invoke: privilégios ─────────
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAll,
        ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // SetNamedSecurityInfo direto — OWNER-only é O(1), sem tocar DACL (que dispara journal/Defender em pastas)
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int SetNamedSecurityInfo(string pObjectName, int ObjectType, int SecurityInfo,
        byte[]? psidOwner, byte[]? psidGroup, byte[]? pDacl, byte[]? pSacl);

    // Probe de existência nativo — distingue "não existe" de "existe mas ACL nega leitura"
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    // Probe de acesso REAL: abre o item para leitura. GetFileAttributesW NÃO detecta deny ACE
    // (passa mesmo em arquivo negado quando o processo é elevado/dono) — CreateFile é o teste
    // fiel: FILE_READ_DATA é o direito que o deny realmente bloqueia.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    private const int SE_FILE_OBJECT = 1;
    private const int OWNER_SECURITY_INFORMATION = 0x00000001;

    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const int SE_PRIVILEGE_ENABLED = 0x0002;

    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_NOT_READY = 21;

    // ★ CORREÇÃO 28/09: LUID é { DWORD; LONG } (alinhamento 4). Com `long` (alinhado a 8) o campo
    // caía no offset 8, o Windows lia um LUID inválido e AdjustTokenPrivileges devolvia
    // TRUE + ERROR_NOT_ALL_ASSIGNED (1300): **nenhum privilégio era habilitado**, e o
    // take ownership in-process só funcionava quando caía no fallback takeown.exe/icacls.
    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    /// <summary>
    /// Abre o item para leitura e retorna false só quando a ACL realmente nega (erro 5/21).
    /// Erro 32 (compartilhamento por outro processo) NÃO é problema de ACL → retorna true
    /// (o takeown não precisa mexer no DACL por causa disso).
    /// </summary>
    private static bool CanReadOpen(string target)
    {
        try
        {
            IntPtr h = CreateFileW(target, GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (h == new IntPtr(-1) || h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_ACCESS_DENIED || err == ERROR_NOT_READY) return false;
                return true; // erro 32/outros = não é ACL
            }
            CloseHandle(h);
            return true;
        }
        catch { return true; }
    }

    /// <summary>
    /// Habilita privilégios apenas durante a operação e restaura o estado anterior
    /// do token ao sair do escopo.
    /// </summary>
    private sealed class PrivilegeScope : IDisposable
    {
        private IntPtr _token;
        private readonly List<TOKEN_PRIVILEGES> _previousStates = new();

        internal PrivilegeScope(IntPtr token) => _token = token;

        internal bool TryEnable(string privilegeName, out int error)
        {
            error = 0;
            if (!LookupPrivilegeValue(null, privilegeName, out LUID luid))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            IntPtr previous = Marshal.AllocHGlobal(1024);
            IntPtr returned = Marshal.AllocHGlobal(sizeof(uint));
            try
            {
                Marshal.WriteInt32(returned, 0);
                Marshal.SetLastPInvokeError(0);
                bool adjusted = AdjustTokenPrivileges(_token, false, ref tp, 1024, previous, returned);
                error = Marshal.GetLastWin32Error();
                uint previousLength = unchecked((uint)Marshal.ReadInt32(returned));
                if (previousLength > 1024)
                {
                    error = 13; // ERROR_INVALID_DATA
                    return false;
                }
                if (previousLength >= (uint)Marshal.SizeOf<TOKEN_PRIVILEGES>())
                    _previousStates.Add(Marshal.PtrToStructure<TOKEN_PRIVILEGES>(previous));
                return adjusted && error == 0;
            }
            finally
            {
                Marshal.FreeHGlobal(previous);
                Marshal.FreeHGlobal(returned);
            }
        }

        public void Dispose()
        {
            if (_token == IntPtr.Zero) return;
            try
            {
                for (int i = _previousStates.Count - 1; i >= 0; i--)
                {
                    var previous = _previousStates[i];
                    Marshal.SetLastPInvokeError(0);
                    if (!AdjustTokenPrivileges(_token, false, ref previous, 0, IntPtr.Zero, IntPtr.Zero) ||
                        Marshal.GetLastWin32Error() != 0)
                        Logger.LogWarning("TakeOwnership", "Falha ao restaurar o estado anterior de um privilégio do token.");
                }
            }
            finally
            {
                CloseHandle(_token);
                _token = IntPtr.Zero;
                _previousStates.Clear();
            }
        }
    }

    private static bool TryEnablePrivileges(out PrivilegeScope? scope, bool restoringOwner = false)
    {
        scope = null;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return false;
        var candidate = new PrivilegeScope(token);
        var required = restoringOwner
            ? new[] { "SeTakeOwnershipPrivilege", "SeRestorePrivilege" }
            : new[] { "SeTakeOwnershipPrivilege" };
        foreach (string privilege in required)
        {
            if (!candidate.TryEnable(privilege, out int error))
            {
                Logger.Log($"[TAKE OWNERSHIP] {privilege} NÃO habilitado (erro {error}{(error == 1300 ? ", ERROR_NOT_ALL_ASSIGNED" : "")}).");
                candidate.Dispose();
                return false;
            }
        }
        scope = candidate;
        return true;
    }

    /// <summary>
    /// Probe de existência à prova de ACL. O .NET Directory.Exists/File.Exists retorna
    /// FALSE quando o caminho existe mas a ACL nega leitura (ex: C:\Windows.old) — aqui
    /// distinguimos:
    ///   retorno 0  → existe (isDir correto)
    ///   retorno 5/21 → EXISTE mas acesso negado (isDir = true por segurança; dono pode
    ///                   ser setado via SetNamedSecurityInfo sem permissão de leitura)
    ///   retorno 2/3/53 → realmente não existe
    /// </summary>
    public static int ProbePath(string path, out bool exists, out bool isDir, out int errorCode)
    {
        exists = false;
        isDir = false;
        errorCode = 0;
        try
        {
            uint attrs = GetFileAttributesW(path);
            if (attrs != INVALID_FILE_ATTRIBUTES)
            {
                exists = true;
                isDir = (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
                return 0;
            }
            errorCode = Marshal.GetLastWin32Error();
            if (errorCode == ERROR_ACCESS_DENIED || errorCode == ERROR_NOT_READY)
            {
                // Existe, mas a ACL nega o probe — assumimos pasta; o SetNamedSecurityInfo
                // (WRITE_OWNER) funciona sem ler nada.
                exists = true;
                isDir = true;
                return errorCode;
            }
            return errorCode;
        }
        catch { return 0; }
    }

    // ───────── API pública ─────────

    public sealed class Result
    {
        public int Total;
        public int Success;
        public int Failed;
        public List<string> Errors = new();
        /// <summary>True quando o fallback clássico (takeown.exe + icacls) foi usado e completou.</summary>
        public bool FallbackUsed;
        /// <summary>Mensagem descritiva do fallback clássico.</summary>
        public string FallbackMessage = "";
        /// <summary>True quando a operação foi interrompida por CancellationToken.</summary>
        public bool Cancelled;
        public bool Ok => Failed == 0 && !Cancelled;
    }

    /// <summary>
    /// Assume propriedade + FullControl de um arquivo ou pasta (recursivo se pasta).
    /// Tudo in-process: zero spawns, progress reportável, cancelável.
    /// O fallback recursivo icacls não é executado automaticamente: ele altera DACLs
    /// de toda a árvore e pode modificar permissões legítimas já existentes.
    /// </summary>
    public static Result TakeOwn(string path, bool recursive, Action<int>? progress = null, CancellationToken ct = default)
        => TakeOwn(path, recursive, (done, total, file) => progress?.Invoke(done), ct);

    public static Result TakeOwn(string path, bool recursive, Action<int, int, string>? progressDetailed, CancellationToken ct = default)
        => TakeOwn(path, recursive, progressDetailed, grantFullControlOnDirs: true, ct);

    public static Result TakeOwn(string path, bool recursive, Action<int, int, string>? progressDetailed, bool grantFullControlOnDirs, CancellationToken ct = default)
        => TakeOwnCore(path, recursive, progressDetailed, grantFullControlOnDirs, allowClassicFallback: false, ct);

    public static Result TakeOwn(string path, bool recursive, Action<int, int, string>? progressDetailed, bool grantFullControlOnDirs, bool allowClassicFallback, CancellationToken ct = default)
        => TakeOwnCore(path, recursive, progressDetailed, grantFullControlOnDirs, allowClassicFallback, ct);

    private static Result TakeOwnCore(string path, bool recursive, Action<int, int, string>? progressDetailed, bool grantFullControlOnDirs, bool allowClassicFallback, CancellationToken ct)
    {
        var result = new Result();

        if (!TryEnablePrivileges(out var privilegeScope))
        {
            string msg = "Privilégios de administrador indisponíveis (SeTakeOwnershipPrivilege não pôde ser habilitado). Execute o KitLugia como Administrador (UAC).";
            Logger.Log($"[TAKE OWNERSHIP] {msg}");
            result.Errors.Add(msg);
            result.Failed++;
            return result;
        }
        using var activePrivilegeScope = privilegeScope;

        bool isDir;
        if (File.Exists(path)) isDir = false;
        else if (Directory.Exists(path)) isDir = true;
        else
        {
            int probe = ProbePath(path, out bool exists, out isDir, out int errCode);
            if (!exists && probe != ERROR_ACCESS_DENIED && probe != ERROR_NOT_READY)
            {
                result.Errors.Add($"Caminho não encontrado: {path} (erro {probe})");
                result.Failed++;
                Logger.Log($"[TAKE OWNERSHIP] Caminho não encontrado: {path} (erro {probe})");
                return result;
            }
            Logger.Log($"[TAKE OWNERSHIP] Caminho existe mas ACL nega leitura (erro {errCode}) — assumindo como pasta: {path}");
        }

        // Nunca começar uma operação recursiva a partir de um link/junction:
        // SetNamedSecurityInfo e as APIs gerenciadas podem resolver o destino,
        // fazendo a operação escapar da árvore explicitamente escolhida.
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                const string message = "O caminho inicial é um link/reparse point; operação recusada para evitar alterar o destino.";
                result.Errors.Add(message);
                result.Failed++;
                Logger.Log($"[TAKE OWNERSHIP] {message} {path}");
                return result;
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Não foi possível validar o caminho inicial com segurança: {ex.Message}");
            result.Failed++;
            return result;
        }

        // FIX PT-BR: usar SID bem conhecido em vez de "Administrators"/"Administradores" hard-coded.
        // Em PT-BR o grupo é "Administradores", em EN é "Administrators" — NTAccount traduz falha.
        // SID S-1-5-32-544 funciona em qualquer idioma.
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        // OTIMIZADO: ambos sem herança (None) — cada item ganha ACE explícito via loop.
        // CI|OI faz o Windows propagar o ACE para TODOS os filhos em cada SetAccessControl,
        // causando O(n²): raiz 1739ms, KitLugia.GUI 963ms mesmo com folhas→raiz.
        // Com None cada SetAccessControl é O(1) (~2-5ms). Como já iteramos todos os itens
        // explicitamente, herança é redundante.
        var dirRule = new FileSystemAccessRule(
            adminSid, FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Allow);
        var fileRule = new FileSystemAccessRule(
            adminSid, FileSystemRights.FullControl,
            InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Allow);

        // Pré-contagem (best effort) para o progresso — falha silenciosamente em árvores negadas.
        int preCount = 0;
        if (isDir && recursive)
        {
            try
            {
                var enumOpts = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint, // NÃO seguir junctions/symlinks (loops!)
                    ReturnSpecialDirectories = false
                };
                preCount = Directory.EnumerateFileSystemEntries(path, "*", enumOpts).Count();
            }
            catch { }
        }
        result.Total = Math.Max(1, preCount + 1);

        int done = 0;
        bool skippedReparsePoint = false;
        void Report(string cur)
        {
            done++;
            if (done > result.Total) result.Total = done; // árvore negada descobriu mais itens
            if (done % 10 == 0 || done <= 3 || done == result.Total)
                progressDetailed?.Invoke(done, result.Total, cur);
        }

        // ── dono de um item ──
        void OwnOne(string target, bool dirTarget)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                if (!grantFullControlOnDirs)
                {
                    // MODO RÁPIDO: OWNER-only via SetNamedSecurityInfo — 70ms→1ms, 1838ms→20ms.
                    // Funciona SEM permissão de leitura (WRITE_OWNER + SeTakeOwnershipPrivilege),
                    // ou seja, também em arquivos/pastas 100% negados (Windows.old).
                    byte[] ownerBytes = new byte[adminSid.BinaryLength];
                    adminSid.GetBinaryForm(ownerBytes, 0);
                    int err = SetNamedSecurityInfo(target, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, ownerBytes, null, null, null);
                    if (err != 0) throw new Win32Exception(err);

                    // Trocar o dono não remove ACEs DENY explícitas. Não substituímos a DACL
                    // automaticamente: isso apagaria permissões legítimas de usuários/serviços.
                    if (!CanReadOpen(target))
                    {
                        result.Failed++;
                        if (result.Errors.Count < 20)
                            result.Errors.Add($"{Path.GetFileName(target)}: propriedade alterada, mas o acesso continua negado por ACL ou indisponibilidade do item; DACL preservada.");
                        Logger.Log($"[TAKE OWNERSHIP] Acesso continua negado após alterar owner; DACL preservada: {target}");
                        return;
                    }
                }
                else if (dirTarget)
                {
                    // MODO COMPLETO (checkbox marcado): Owner + FullControl — lento mas garante ACE visível na pasta
                    var dInfo = new DirectoryInfo(target);
                    var dSec = dInfo.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
                    dSec.SetOwner(adminSid);
                    dSec.ResetAccessRule(dirRule);
                    dInfo.SetAccessControl(dSec);
                }
                else
                {
                    var fInfo = new FileInfo(target);
                    var fSec = fInfo.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
                    fSec.SetOwner(adminSid);
                    fSec.ResetAccessRule(fileRule);
                    fInfo.SetAccessControl(fSec);
                }
                result.Success++;
            }
            catch (UnauthorizedAccessException)
            {
                // ACL negou a leitura da ACL gerenciada. Altera somente o owner e preserva
                // integralmente a DACL; sem READ_CONTROL não é seguro reconstruí-la.
                OwnDenied(target, dirTarget);
            }
            catch (Exception ex)
            {
                result.Failed++;
                if (result.Errors.Count < 20) result.Errors.Add($"{Path.GetFileName(target)}: {ex.Message}");
            }
        }

        void OwnDenied(string target, bool dirTarget)
        {
            try
            {
                SetOwnerNative(target, adminSid);
                result.Failed++;
                if (result.Errors.Count < 20)
                    result.Errors.Add($"{Path.GetFileName(target)}: proprietário alterado, mas não foi possível conceder FullControl sem ler a DACL; permissões existentes foram preservadas.");
                Logger.Log($"[TAKE OWNERSHIP] Owner alterado; DACL preservada por não haver leitura segura: {target}");
            }
            catch (Exception ex)
            {
                result.Failed++;
                if (result.Errors.Count < 20) result.Errors.Add($"{Path.GetFileName(target)}: {ex.Message}");
            }
        }

        // ── execução ──
        if (!isDir)
        {
            OwnOne(path, dirTarget: false);
            Report(path);
        }
        else
        {
            // PAI PRIMEIRO (BFS): em árvores negadas (Windows.old), o dono da pasta destrava
            // o acesso do nível seguinte — folhas→raiz (ordem antiga) falhava em tudo.
            OwnOne(path, dirTarget: true);
            Report(path);

            if (recursive)
            {
                var queue = new Queue<string>();
                queue.Enqueue(path);
                while (queue.Count > 0)
                {
                    if (ct.IsCancellationRequested) break;
                    string dir = queue.Dequeue();

                    string[] files = Array.Empty<string>();
                    try { files = Directory.GetFiles(dir); } catch { /* negado mesmo após dono — tenta de novo abaixo */ }
                    if (files.Length == 0 && !ct.IsCancellationRequested)
                    {
                        // 2ª tentativa: após tomar posse da pasta, a leitura costuma destravar
                        try { files = Directory.GetFiles(dir); } catch { }
                    }
                    foreach (var f in files)
                    {
                        // Arquivos também podem ser symlinks/reparse points; não
                        // deixar o caminho nativo alterar um alvo fora da árvore.
                        try
                        {
                            if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0)
                            {
                                skippedReparsePoint = true;
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            // Se não conseguimos confirmar que o item não é reparse point,
                            // não permitimos que o fallback recursivo atravesse essa entrada.
                            skippedReparsePoint = true;
                            Logger.Log($"[TAKE OWNERSHIP] Não foi possível validar reparse point; item ignorado e fallback recursivo bloqueado: {f} ({ex.Message})");
                            continue;
                        }
                        OwnOne(f, dirTarget: false);
                        Report(f);
                    }

                    string[] subs = Array.Empty<string>();
                    try { subs = Directory.GetDirectories(dir); } catch { }
                    if (subs.Length == 0 && !ct.IsCancellationRequested)
                    {
                        try { subs = Directory.GetDirectories(dir); } catch { }
                    }
                    foreach (var sub in subs)
                    {
                        // evita loop em junction/symlink (ex: Windows.old\Documents and Settings → C:\Users)
                        try
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                            {
                                skippedReparsePoint = true;
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            skippedReparsePoint = true;
                            Logger.Log($"[TAKE OWNERSHIP] Não foi possível validar reparse point; diretório ignorado e fallback recursivo bloqueado: {sub} ({ex.Message})");
                            continue;
                        }
                        OwnOne(sub, dirTarget: true);
                        Report(sub);
                        queue.Enqueue(sub);
                    }
                }
            }
        }

        // ── Fallback clássico opcional: takeown.exe + icacls com SID ──
        // Não é habilitado pelos overloads padrão: icacls /grant recursivo altera DACLs
        // de toda a árvore. Só pode ser executado por chamada que faça opt-in explícito.
        if (skippedReparsePoint)
        {
            result.Failed++;
            result.Errors.Add("Um ou mais reparse points foram ignorados por segurança; fallback recursivo desativado para não alcançar destinos externos.");
        }

        if (allowClassicFallback && result.Failed > 0 && !skippedReparsePoint && !ct.IsCancellationRequested)
        {
            var fb = RunClassicTakeOwn(path);
            result.FallbackUsed = true;
            if (fb.Ok)
            {
                result.FallbackMessage = fb.Message;
                result.Success = result.Total;
                result.Failed = 0;
                result.Errors.Clear();
                Logger.Log($"[TAKE OWNERSHIP] Fallback clássico completou: {fb.Message}");
            }
            else
            {
                result.FallbackMessage = "Fallback clássico também falhou: " + fb.Message;
                result.Errors.Add(result.FallbackMessage);
                Logger.Log($"[TAKE OWNERSHIP] {result.FallbackMessage}");
            }
        }

        // Itens ainda não processados por cancelamento não podem ser reportados
        // como sucesso apenas porque nenhum item já visitado falhou.
        result.Cancelled = ct.IsCancellationRequested;
        if (result.Cancelled)
        {
            result.Failed++;
            result.Errors.Add("Operação cancelada; a árvore pode ter ficado parcialmente processada.");
        }

        Logger.Log($"[TAKE OWNERSHIP] {path}: {result.Success}/{result.Total} ok, {result.Failed} falhas{(ct.IsCancellationRequested ? " (cancelado)" : "")}{(result.FallbackUsed ? " [fallback clássico usado]" : "")}");
        return result;
    }

    /// <summary>Variante com profiling por arquivo — só para bench/diagnóstico.</summary>
    public static Result TakeOwnWithProfiling(string path, bool recursive, out Dictionary<string, long> perFileMs, CancellationToken ct = default)
    {
        perFileMs = new Dictionary<string, long>();
        var swTotal = Stopwatch.StartNew();
        var result = TakeOwn(path, recursive, (done, total, cur) => { }, ct);
        swTotal.Stop();
        return result;
    }

    /// <summary>Altera somente o proprietário via SetNamedSecurityInfo, sem tocar na DACL.</summary>
    private static void SetOwnerNative(string target, SecurityIdentifier ownerSid)
    {
        byte[] ownerBytes = new byte[ownerSid.BinaryLength];
        ownerSid.GetBinaryForm(ownerBytes, 0);
        int err = SetNamedSecurityInfo(target, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION,
            ownerBytes, null, null, null);
        if (err != 0) throw new Win32Exception(err);
    }

    private static (bool Ok, string Message) RunClassicTakeOwn(string path)
    {
        try
        {
            Logger.Log($"[TAKE OWNERSHIP] Fallback clássico (takeown.exe + icacls, SID locale-proof) em: {path}");
            int code1 = RunTool("takeown.exe", new[] { "/f", path, "/r", "/d", "y" }, 15 * 60 * 1000);
            if (code1 != 0) return (false, $"takeown.exe exit {code1}");
            // *S-1-5-32-544 = Administradores (qualquer idioma). /c continua em erro, /l não segue symlinks.
            int code2 = RunTool("icacls.exe", new[] { path, "/grant", "*S-1-5-32-544:F", "/t", "/c", "/l", "/q" }, 15 * 60 * 1000);
            if (code2 != 0) return (false, $"icacls.exe exit {code2}");
            return (true, "Take ownership completo via takeown.exe + icacls (fallback clássico).");
        }
        catch (Exception ex)
        {
            Logger.Log($"[TAKE OWNERSHIP] Fallback clássico ERRO: {ex.Message}");
            return (false, ex.Message);
        }
    }

    private static int RunTool(string exe, IReadOnlyList<string> arguments, int timeoutMs)
    {
        // Resolve explicitamente no diretório do Windows e usa ArgumentList para
        // evitar ambiguidade de aspas/metacaracteres em caminhos fornecidos pelo usuário.
        string systemExe = Path.Combine(Environment.SystemDirectory, exe);
        var startInfo = new ProcessStartInfo(systemExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using var p = Process.Start(startInfo);
        if (p == null) return -1;

        // Ler stdout até EOF antes de stderr (ou vice-versa) pode bloquear quando
        // o pipe não lido enche. Consome os dois simultaneamente e limita o log.
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        var outputLock = new object();
        void AppendBounded(System.Text.StringBuilder target, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            lock (outputLock)
            {
                if (target.Length >= 4096) return;
                int remaining = 4096 - target.Length;
                target.Append(value.AsSpan(0, Math.Min(value.Length, remaining)));
            }
        }
        p.OutputDataReceived += (_, e) => AppendBounded(stdout, e.Data is null ? null : e.Data + Environment.NewLine);
        p.ErrorDataReceived += (_, e) => AppendBounded(stderr, e.Data is null ? null : e.Data + Environment.NewLine);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(entireProcessTree: true); } catch { Logger.LogWarning("Unknown", "Falha ao encerrar processo auxiliar após timeout."); }
            try { p.WaitForExit(5000); } catch { }
            return -2;
        }
        // Garante que os eventos assíncronos já foram drenados.
        p.WaitForExit();
        Logger.Log($"[TAKE OWNERSHIP] {exe} exit={p.ExitCode} out={stdout} err={stderr}");
        return p.ExitCode;
    }

    /// <summary>
    /// Define o owner como TrustedInstaller — SID fixo, locale-proof.
    /// Isto NÃO restaura o owner original nem a DACL anterior; é apenas uma
    /// operação de owner direcionada para itens cujo proprietário esperado é TI.
    /// </summary>
    public static bool RestoreToTrustedInstaller(string path)
    {
        try
        {
            if (!TryEnablePrivileges(out var privilegeScope, restoringOwner: true))
            {
                Logger.Log("[TAKE OWNERSHIP] Não foi possível habilitar os privilégios para restaurar o proprietário.");
                return false;
            }
            using var activePrivilegeScope = privilegeScope;
            // SID do TrustedInstaller (S-1-5-80-3139157870-2983391045-3678747466-658725712-1809340420)
            var ti = new SecurityIdentifier("S-1-5-80-3139157870-2983391045-3678747466-658725712-1809340420");

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                int probe = ProbePath(path, out _, out _, out _);
                if (probe != ERROR_ACCESS_DENIED && probe != ERROR_NOT_READY)
                    return false;
            }

            byte[] ownerBytes = new byte[ti.BinaryLength];
            ti.GetBinaryForm(ownerBytes, 0);
            int err = SetNamedSecurityInfo(path, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, ownerBytes, null, null, null);
            if (err != 0)
            {
                Logger.Log($"[TAKE OWNERSHIP] Restore TI falhou: {new Win32Exception(err).Message}");
                return false;
            }
            return true;
        }
        catch (Exception ex) { Logger.Log($"[TAKE OWNERSHIP] Restore TI falhou: {ex.Message}"); return false; }
    }
}