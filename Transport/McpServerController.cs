using System;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Threading;
using dnSpy.Contracts.Output;
using dnSpy.Contracts.Text;
using DnSpyMCP.Protocol;
using DnSpyMCP.Settings;

namespace DnSpyMCP.Transport {
	/// <summary>
	/// Owns the lifetime of the HTTP server: auto-start at app load, manual start/stop from the
	/// Extension menu, and a restart whenever the relevant settings change.
	/// </summary>
	[Export(typeof(McpServerController))]
	sealed class McpServerController {
		static readonly Guid OutputPaneGuid = new Guid("2F0F1B72-1A83-4C5D-9E62-7A4C6B9E1D34");

		readonly McpDispatcher dispatcher;
		readonly McpSettings settings;
		readonly IOutputService outputService;
		readonly Dispatcher uiDispatcher;
		readonly object lockObj = new object();

		McpHttpServer? server;
		IOutputTextPane? outputPane;

		[ImportingConstructor]
		McpServerController(McpDispatcher dispatcher, McpSettings settings, IOutputService outputService) {
			this.dispatcher = dispatcher;
			this.settings = settings;
			this.outputService = outputService;
			uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

			Logger.Sink = WriteToOutputPane;
			settings.PropertyChanged += (_, _) => OnSettingsChanged();
		}

		public bool IsRunning {
			get {
				lock (lockObj)
					return server?.IsRunning == true;
			}
		}

		public string BaseUrl {
			get {
				lock (lockObj)
					return server?.BaseUrl ?? string.Empty;
			}
		}

		public int ActiveSessions {
			get {
				lock (lockObj)
					return server?.ActiveSessions ?? 0;
			}
		}

		public int ToolCount => dispatcher.ToolCount;

		/// <summary>Called from <c>TheExtension</c> once dnSpy has finished loading.</summary>
		public void OnAppLoaded() {
			if (!settings.AutoStart) {
				Logger.Info("MCP server auto-start is off; start it from the Extension menu.");
				return;
			}
			try {
				Start();
			}
			catch (Exception ex) {
				// Never let a port conflict stop dnSpy from starting up.
				Logger.Error("MCP server auto-start failed", ex);
			}
		}

		public void Start() {
			lock (lockObj) {
				if (server?.IsRunning == true)
					return;
				server?.Dispose();
				server = new McpHttpServer(dispatcher, settings);
				server.Start();
			}
		}

		public void Stop() {
			lock (lockObj) {
				server?.Stop();
				server?.Dispose();
				server = null;
			}
		}

		public void Restart() {
			Stop();
			Start();
		}

		void OnSettingsChanged() {
			// Only a running server needs to react; the next Start() picks up everything anyway.
			if (!IsRunning)
				return;
			try {
				Logger.Info("Settings changed, restarting the MCP server");
				Restart();
			}
			catch (Exception ex) {
				Logger.Error("Restart after a settings change failed", ex);
			}
		}

		void WriteToOutputPane(LogLevel level, string line) {
			// Logger is called from HTTP worker threads; the output pane is UI-thread only.
			if (!uiDispatcher.CheckAccess()) {
				uiDispatcher.BeginInvoke(new Action(() => WriteToOutputPane(level, line)), DispatcherPriority.Background);
				return;
			}
			try {
				outputPane ??= outputService.Create(OutputPaneGuid, "MCP Server", ContentTypes.Text);
				var color = level switch {
					LogLevel.Error => BoxedTextColor.Error,
					LogLevel.Warning => BoxedTextColor.Yellow,
					_ => BoxedTextColor.Text,
				};
				outputPane.WriteLine(color, line);
			}
			catch (Exception) {
				// The output pane isn't available yet (or at all). The ring buffer still has the line.
			}
		}
	}
}
