using System.IO.Pipes;

namespace LookHere.Windows.Agent;

/// <summary>Relay the local JSON lines protocol between a single extension and the tray app.</summary>
internal static class AttachBridge
{
	/// <summary>Exit when either side closes. Reload probes never start an app.</summary>
	public static async Task<int> RunAsync(string[] args)
	{
		// Only local profiles are supported; never join a relay session.
		var running_only = false;
		for (var i = 0; i != args.Length; ++i)
		{
			// Reject unknown options before considering an app launch.
			switch (args[i])
			{
				case "--running-only":
				{
					// Only connect to an existing pipe.
					running_only = true;
					break;
				}
				case "--profile" when i + 1 < args.Length:
				{
					// Use the same isolation as the tray and MCP.
					AppConfig.Profile = args[++i];
					break;
				}
				default:
				{
					// Reserve stdout for pipe messages.
					await Console.Error.WriteLineAsync($"Unknown argument: {args[i]}").ConfigureAwait(false);
					return 2;
				}
			}
		}
		try
		{
			// On startup, wait for the tray to finish initialising.
			if (!running_only)
				await LocalApi.EnsureAppAsync().ConfigureAwait(false);

			// Relay bytes unchanged. Stdin can block indefinitely, so do not wait for it when the app closes.
			await using var pipe = new NamedPipeClientStream(".", LocalApi.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			await pipe.ConnectAsync(running_only ? 300 : 5000).ConfigureAwait(false);
			var output = pipe.CopyToAsync(Console.OpenStandardOutput());
			var input = Task.Run(() => Console.OpenStandardInput().CopyToAsync(pipe));
			var completed = await Task.WhenAny(input, output).ConfigureAwait(false);
			await completed.ConfigureAwait(false);
			return 0;
		}
		catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
		{
			// A missing tray is normal during a reload probe.
			if (!running_only || ex is not TimeoutException)
				await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);

			return 1;
		}
	}
}
