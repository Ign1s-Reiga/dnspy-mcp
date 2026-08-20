using System;
using System.ComponentModel.Composition;
using System.Windows;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Menus;
using DnSpyMCP.Transport;

namespace DnSpyMCP {
	static class McpMenuConstants {
		public const string APP_MENU_MCP = "9C4B0A1E-63D7-4F8C-B5A2-0E7F3D6C81B4";
		public const string GROUP_MCP_SERVER = "0,1B5E7C90-2A44-4D31-8F6B-C0D9E2A54F17";
		public const string GROUP_MCP_INFO = "10,7D3A9F52-8C61-4B0E-A7D4-95E1B8C30A26";
	}

	[ExportMenu(OwnerGuid = MenuConstants.APP_MENU_GUID, Guid = McpMenuConstants.APP_MENU_MCP,
		Order = MenuConstants.ORDER_APP_MENU_DEBUG + 0.2, Header = "_MCP")]
	sealed class McpMenu : IMenu {
	}

	[ExportMenuItem(OwnerGuid = McpMenuConstants.APP_MENU_MCP, Header = "_Start Server",
		Group = McpMenuConstants.GROUP_MCP_SERVER, Order = 0)]
	sealed class StartServerCommand : MenuItemBase {
		readonly McpServerController controller;

		[ImportingConstructor]
		StartServerCommand(McpServerController controller) => this.controller = controller;

		public override bool IsEnabled(IMenuItemContext context) => !controller.IsRunning;

		public override void Execute(IMenuItemContext context) {
			try {
				controller.Start();
				MsgBox.Instance.Show($"MCP server started.\n\n{DescribeEndpoints(controller)}");
			}
			catch (Exception ex) {
				MsgBox.Instance.Show($"Could not start the MCP server.\n\n{ex.Message}");
			}
		}

		internal static string DescribeEndpoints(McpServerController controller) =>
			$"Streamable HTTP:  {controller.BaseUrl}/mcp\n" +
			$"HTTP+SSE (legacy): {controller.BaseUrl}/sse\n" +
			$"Health:            {controller.BaseUrl}/health";
	}

	[ExportMenuItem(OwnerGuid = McpMenuConstants.APP_MENU_MCP, Header = "S_top Server",
		Group = McpMenuConstants.GROUP_MCP_SERVER, Order = 10)]
	sealed class StopServerCommand : MenuItemBase {
		readonly McpServerController controller;

		[ImportingConstructor]
		StopServerCommand(McpServerController controller) => this.controller = controller;

		public override bool IsEnabled(IMenuItemContext context) => controller.IsRunning;

		public override void Execute(IMenuItemContext context) {
			controller.Stop();
			MsgBox.Instance.Show("MCP server stopped.");
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenuConstants.APP_MENU_MCP, Header = "_Restart Server",
		Group = McpMenuConstants.GROUP_MCP_SERVER, Order = 20)]
	sealed class RestartServerCommand : MenuItemBase {
		readonly McpServerController controller;

		[ImportingConstructor]
		RestartServerCommand(McpServerController controller) => this.controller = controller;

		public override bool IsEnabled(IMenuItemContext context) => controller.IsRunning;

		public override void Execute(IMenuItemContext context) {
			try {
				controller.Restart();
				MsgBox.Instance.Show($"MCP server restarted.\n\n{StartServerCommand.DescribeEndpoints(controller)}");
			}
			catch (Exception ex) {
				MsgBox.Instance.Show($"Could not restart the MCP server.\n\n{ex.Message}");
			}
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenuConstants.APP_MENU_MCP, Header = "Copy _Endpoint URL",
		Group = McpMenuConstants.GROUP_MCP_INFO, Order = 0)]
	sealed class CopyEndpointCommand : MenuItemBase {
		readonly McpServerController controller;

		[ImportingConstructor]
		CopyEndpointCommand(McpServerController controller) => this.controller = controller;

		public override bool IsEnabled(IMenuItemContext context) => controller.IsRunning;

		public override void Execute(IMenuItemContext context) {
			try {
				Clipboard.SetText($"{controller.BaseUrl}/mcp");
			}
			catch (Exception ex) {
				MsgBox.Instance.Show($"Could not copy to the clipboard.\n\n{ex.Message}");
			}
		}
	}

	[ExportMenuItem(OwnerGuid = McpMenuConstants.APP_MENU_MCP, Header = "Server _Status",
		Group = McpMenuConstants.GROUP_MCP_INFO, Order = 10)]
	sealed class ServerStatusCommand : MenuItemBase {
		readonly McpServerController controller;

		[ImportingConstructor]
		ServerStatusCommand(McpServerController controller) => this.controller = controller;

		public override void Execute(IMenuItemContext context) {
			if (!controller.IsRunning) {
				MsgBox.Instance.Show($"MCP server is stopped.\n\n{controller.ToolCount} tools registered.");
				return;
			}
			MsgBox.Instance.Show(
				$"MCP server is running.\n\n" +
				$"{StartServerCommand.DescribeEndpoints(controller)}\n\n" +
				$"Tools:    {controller.ToolCount}\n" +
				$"Sessions: {controller.ActiveSessions}");
		}
	}
}
