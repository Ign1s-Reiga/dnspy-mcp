using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DnSpyMCP.Transport {
	/// <summary>
	/// One open <c>text/event-stream</c> response. Writes are serialized because both the request
	/// worker and the keep-alive timer push into the same socket.
	/// </summary>
	sealed class SseChannel : IDisposable {
		static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

		readonly HttpListenerResponse response;
		readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
		readonly CancellationTokenSource closed = new CancellationTokenSource();
		readonly TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		int disposed;

		public CancellationToken ClosedToken => closed.Token;

		/// <summary>Completes when the stream ends, either because we closed it or the peer went away.</summary>
		public Task Completion => completion.Task;

		SseChannel(HttpListenerResponse response) => this.response = response;

		public static SseChannel Start(HttpListenerContext context) {
			var response = context.Response;
			response.StatusCode = 200;
			response.ContentType = "text/event-stream";
			response.Headers["Cache-Control"] = "no-cache, no-store";
			response.Headers["X-Accel-Buffering"] = "no";
			response.KeepAlive = true;
			// Chunked, because the length of an event stream isn't known up front.
			response.SendChunked = true;

			var channel = new SseChannel(response);
			_ = channel.KeepAliveLoopAsync();
			return channel;
		}

		/// <summary>Sends a JSON-RPC payload as a <c>message</c> event.</summary>
		public Task SendMessageAsync(string json) => SendAsync("message", json);

		public async Task SendAsync(string eventName, string data) {
			var frame = new StringBuilder();
			if (!string.IsNullOrEmpty(eventName))
				frame.Append("event: ").Append(eventName).Append('\n');
			// A payload containing newlines has to be split across several data: lines.
			foreach (var line in data.Split('\n'))
				frame.Append("data: ").Append(line.TrimEnd('\r')).Append('\n');
			frame.Append('\n');
			await WriteRawAsync(frame.ToString()).ConfigureAwait(false);
		}

		async Task WriteRawAsync(string text) {
			if (Volatile.Read(ref disposed) != 0)
				return;
			var bytes = Encoding.UTF8.GetBytes(text);
			await writeLock.WaitAsync().ConfigureAwait(false);
			try {
				await response.OutputStream.WriteAsync(bytes, 0, bytes.Length, closed.Token).ConfigureAwait(false);
				await response.OutputStream.FlushAsync(closed.Token).ConfigureAwait(false);
			}
			catch (Exception) {
				// The client hung up (or we're shutting down). Tear the channel down quietly.
				Dispose();
			}
			finally {
				writeLock.Release();
			}
		}

		async Task KeepAliveLoopAsync() {
			try {
				while (!closed.IsCancellationRequested) {
					await Task.Delay(KeepAliveInterval, closed.Token).ConfigureAwait(false);
					// An SSE comment: ignored by clients, but it keeps proxies and NAT tables awake
					// and tells us promptly when the peer is gone.
					await WriteRawAsync(": keep-alive\n\n").ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) {
			}
			catch (Exception ex) {
				Logger.Error("SSE keep-alive stopped", ex);
			}
		}

		public void Dispose() {
			if (Interlocked.Exchange(ref disposed, 1) != 0)
				return;
			try {
				closed.Cancel();
			}
			catch (Exception) {
			}
			try {
				response.OutputStream.Close();
				response.Close();
			}
			catch (Exception) {
				// Already dead; nothing useful to do.
			}
			closed.Dispose();
			completion.TrySetResult(true);
		}
	}
}
