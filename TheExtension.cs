using System.Collections.Generic;
using System.ComponentModel.Composition;
using dnSpy.Contracts.Extension;
using DnSpyMCP.Transport;

namespace DnSpyMCP {
	/// <summary>
	/// The extension entry point dnSpy looks for. All it does is tie the server's lifetime to the
	/// application's; everything else lives behind MEF.
	/// </summary>
	[ExportExtension]
	sealed class TheExtension : IExtension {
		readonly McpServerController controller;

		[ImportingConstructor]
		TheExtension(McpServerController controller) => this.controller = controller;

		public IEnumerable<string> MergedResourceDictionaries {
			get { yield break; }
		}

		public ExtensionInfo ExtensionInfo => new ExtensionInfo {
			ShortDescription = "MCP server exposing dnSpy's loaded assemblies over Streamable HTTP and HTTP+SSE",
		};

		public void OnEvent(ExtensionEvent @event, object? obj) {
			switch (@event) {
			case ExtensionEvent.AppLoaded:
				controller.OnAppLoaded();
				break;
			case ExtensionEvent.AppExit:
				controller.Stop();
				break;
			}
		}
	}
}
