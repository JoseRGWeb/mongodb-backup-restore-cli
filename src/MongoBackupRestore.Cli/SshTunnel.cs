using System.CommandLine;
using System.CommandLine.Invocation;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

internal sealed class SshOptions
{
    private readonly Option<string?> host = new("--ssh-host", "Servidor SSH. Activa el túnel.");
    private readonly Option<string?> user = new("--ssh-user", "Usuario SSH (por defecto, el de OpenSSH).");
    private readonly Option<int?> port = new("--ssh-port", "Puerto SSH (22).");
    private readonly Option<int?> localPort = new("--ssh-local-port", "Puerto en 127.0.0.1 (27018).");
    private readonly Option<FileInfo?> identity = new("--ssh-identity", "Archivo de clave privada de OpenSSH.");

    public SshOptions(Command command)
    {
        command.AddOption(host);
        command.AddOption(user);
        command.AddOption(port);
        command.AddOption(localPort);
        command.AddOption(identity);
    }

    public async Task<SshTunnel?> OpenAsync(InvocationContext context, string mongoHost,
        int mongoPort, string? uri, bool docker)
    {
        var args = context.ParseResult;
        var server = args.GetValueForOption(host);
        var login = args.GetValueForOption(user);
        var sshPort = args.GetValueForOption(port);
        var local = args.GetValueForOption(localPort);
        var key = args.GetValueForOption(identity);
        if (server is null && login is null && sshPort is null && local is null && key is null)
            return null;

        if (string.IsNullOrWhiteSpace(server))
            throw new ArgumentException("Indica --ssh-host para usar las opciones SSH.");
        if (docker || !string.IsNullOrWhiteSpace(uri))
            throw new ArgumentException("SSH no admite --in-docker ni --uri (incluida MONGO_URI). Usa --host y --port.");
        if (sshPort is < 1 or > 65535 || local is < 1 or > 65535 || mongoPort is < 1 or > 65535)
            throw new ArgumentException("Los puertos deben estar entre 1 y 65535.");
        if (login != null && !Regex.IsMatch(login, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]*\z"))
            throw new ArgumentException("Usuario SSH no válido.");
        if (key != null && !key.Exists)
            throw new ArgumentException("No se encuentra el archivo de --ssh-identity.");

        var destination = NormalizeHost(mongoHost);
        if (destination.Contains(':')) destination = $"[{destination}]";
        var localNumber = local ?? 27018;
        var start = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true
            // OpenSSH conserva la terminal y stderr para autenticación y diagnóstico.
        };
        foreach (var name in new[] { "MONGO_PASSWORD", "MONGO_URI", "MONGO_ENCRYPTION_KEY" })
            start.Environment.Remove(name);

        // LocalCommand se ejecuta en el cliente tras autenticar y configurar los reenvíos.
        // La orden es constante. No se interpola ninguna opción del usuario en el shell.
        foreach (var value in new[] {
            "-N", "-T", "-S", "none", "-o", "ForkAfterAuthentication=no",
            "-o", "ExitOnForwardFailure=yes", "-o", "ConnectTimeout=15",
            "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
            "-o", "PermitLocalCommand=yes", "-o", "LocalCommand=echo " + SshTunnel.Ready,
            "-p", (sshPort ?? 22).ToString(),
            "-L", $"127.0.0.1:{localNumber}:{destination}:{mongoPort}"
        }) start.ArgumentList.Add(value);
        if (login != null)
        {
            start.ArgumentList.Add("-l");
            start.ArgumentList.Add(login);
        }
        if (key != null)
        {
            start.ArgumentList.Add("-i");
            start.ArgumentList.Add(key.FullName);
        }
        start.ArgumentList.Add(NormalizeHost(server));
        return await SshTunnel.StartAsync(start, localNumber, context.GetCancellationToken());
    }

    private static string NormalizeHost(string value)
    {
        if (IPAddress.TryParse(value, out var address)) return address.ToString();
        if (!Regex.IsMatch(value, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.-]*\z"))
            throw new ArgumentException("Host no válido. Usa un nombre o IP sin usuario ni puerto.");
        return value;
    }
}

internal sealed class SshTunnel : IAsyncDisposable
{
    internal const string Ready = "MONGO_BR_SSH_READY";
    private readonly Process process;
    private readonly CancellationTokenSource lifetime;
    public int LocalPort { get; }
    public CancellationToken Token => lifetime.Token;

    private SshTunnel(Process process, int localPort, CancellationToken token)
    {
        this.process = process;
        LocalPort = localPort;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        process.Exited += OnExit;
        process.EnableRaisingEvents = true;
    }

    private void OnExit(object? sender, EventArgs args)
    {
        try { lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public static async Task<SshTunnel> StartAsync(ProcessStartInfo start, int localPort,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("No se pudo iniciar SSH.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("No se pudo ejecutar ssh. Comprueba OpenSSH y PATH.", ex);
        }

        var tunnel = new SshTunnel(process, localPort, token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                    if (line.Trim() == Ready && !process.HasExited) return tunnel;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("SSH no confirmó la apertura del túnel en 120 segundos.");
            }
            throw new InvalidOperationException(
                $"SSH no abrió el túnel. Comprueba la autenticación y el puerto local {localPort}.");
        }
        catch
        {
            await tunnel.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        process.Exited -= OnExit;
        try
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
        finally
        {
            process.Dispose();
            lifetime.Dispose();
        }
    }
}
