using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using dnSpy.Contracts.Images;
using dnSpy.Contracts.Settings.Dialog;

namespace DnSpyMCP.Settings {
	[Export(typeof(IAppSettingsPageProvider))]
	sealed class McpAppSettingsPageProvider : IAppSettingsPageProvider {
		readonly McpSettings settings;

		[ImportingConstructor]
		McpAppSettingsPageProvider(McpSettings settings) => this.settings = settings;

		public IEnumerable<AppSettingsPage> Create() {
			yield return new McpAppSettingsPage(settings);
		}
	}

	sealed class McpAppSettingsPage : AppSettingsPage {
		static readonly Guid THE_GUID = new Guid("C1D45E8A-3B27-4A90-8E6F-2B7A0C51D93E");

		public override Guid ParentGuid => Guid.Empty;
		public override Guid Guid => THE_GUID;
		public override double Order => AppSettingsConstants.ORDER_DEBUGGER + 0.2;
		public override string Title => "MCP Server";
		public override ImageReference Icon => DsImages.Assembly;

		public override object? UIObject {
			get {
				if (uiObject is null) {
					uiObject = new McpSettingsControl();
					uiObject.DataContext = newSettings;
				}
				return uiObject;
			}
		}
		McpSettingsControl? uiObject;

		readonly McpSettings globalSettings;
		readonly McpSettings newSettings;

		public McpAppSettingsPage(McpSettings settings) {
			globalSettings = settings;
			newSettings = settings.Clone();
		}

		/// <summary>
		/// Copying into the global instance raises PropertyChanged, which both persists the values and
		/// makes <c>McpServerController</c> restart a running server.
		/// </summary>
		public override void OnApply() => newSettings.CopyTo(globalSettings);

		public override void OnClosed() {
		}
	}
}
