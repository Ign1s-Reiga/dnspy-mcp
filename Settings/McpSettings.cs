using System;
using System.ComponentModel;
using System.ComponentModel.Composition;
using dnSpy.Contracts.MVVM;
using dnSpy.Contracts.Settings;

namespace DnSpyMCP.Settings {
	class McpSettings : ViewModelBase {
		/// <summary>Start the server automatically once dnSpy has finished loading.</summary>
		public bool AutoStart {
			get => autoStart;
			set {
				if (autoStart != value) {
					autoStart = value;
					OnPropertyChanged(nameof(AutoStart));
				}
			}
		}
		bool autoStart = true;

		public int Port {
			get => port;
			set {
				if (port != value) {
					port = value;
					OnPropertyChanged(nameof(Port));
				}
			}
		}
		int port = 5170;

		/// <summary>
		/// Loopback by default. HttpListener needs an elevated process or a netsh URL reservation to
		/// bind anything else, and an MCP server exposing decompiled code has no business on a LAN.
		/// </summary>
		public string BindAddress {
			get => bindAddress;
			set {
				var newValue = value ?? string.Empty;
				if (bindAddress != newValue) {
					bindAddress = newValue;
					OnPropertyChanged(nameof(BindAddress));
				}
			}
		}
		string bindAddress = "127.0.0.1";

		/// <summary>Serve the modern single-endpoint transport on /mcp.</summary>
		public bool EnableStreamableHttp {
			get => enableStreamableHttp;
			set {
				if (enableStreamableHttp != value) {
					enableStreamableHttp = value;
					OnPropertyChanged(nameof(EnableStreamableHttp));
				}
			}
		}
		bool enableStreamableHttp = true;

		/// <summary>Serve the 2024-11-05 HTTP+SSE transport on /sse and /messages.</summary>
		public bool EnableLegacySse {
			get => enableLegacySse;
			set {
				if (enableLegacySse != value) {
					enableLegacySse = value;
					OnPropertyChanged(nameof(EnableLegacySse));
				}
			}
		}
		bool enableLegacySse = true;

		/// <summary>Optional bearer token. Empty means no authentication, which is fine on loopback.</summary>
		public string AuthToken {
			get => authToken;
			set {
				var newValue = value ?? string.Empty;
				if (authToken != newValue) {
					authToken = newValue;
					OnPropertyChanged(nameof(AuthToken));
				}
			}
		}
		string authToken = string.Empty;

		/// <summary>
		/// Reject requests carrying a non-local Origin header. Guards against a web page in the
		/// user's browser driving the server through DNS rebinding.
		/// </summary>
		public bool ValidateOrigin {
			get => validateOrigin;
			set {
				if (validateOrigin != value) {
					validateOrigin = value;
					OnPropertyChanged(nameof(ValidateOrigin));
				}
			}
		}
		bool validateOrigin = true;

		/// <summary>
		/// Gates every write tool. Reading assemblies is harmless; patching method bodies and
		/// overwriting files on disk is not, so it gets its own switch.
		/// </summary>
		public bool EnableEditing {
			get => enableEditing;
			set {
				if (enableEditing != value) {
					enableEditing = value;
					OnPropertyChanged(nameof(EnableEditing));
				}
			}
		}
		bool enableEditing = true;

		/// <summary>Cap on how much decompiled text a single tool call may return.</summary>
		public int MaxResponseCharacters {
			get => maxResponseCharacters;
			set {
				if (maxResponseCharacters != value) {
					maxResponseCharacters = value;
					OnPropertyChanged(nameof(MaxResponseCharacters));
				}
			}
		}
		int maxResponseCharacters = 400_000;

		public McpSettings Clone() => CopyTo(new McpSettings());

		public McpSettings CopyTo(McpSettings other) {
			other.AutoStart = AutoStart;
			other.Port = Port;
			other.BindAddress = BindAddress;
			other.EnableStreamableHttp = EnableStreamableHttp;
			other.EnableLegacySse = EnableLegacySse;
			other.AuthToken = AuthToken;
			other.ValidateOrigin = ValidateOrigin;
			other.EnableEditing = EnableEditing;
			other.MaxResponseCharacters = MaxResponseCharacters;
			return other;
		}
	}

	[Export(typeof(McpSettings))]
	sealed class McpSettingsImpl : McpSettings {
		static readonly Guid SETTINGS_GUID = new Guid("6B7C2E14-5F3A-4E0B-9C41-1D2A8B93F7A0");

		readonly ISettingsService settingsService;

		[ImportingConstructor]
		McpSettingsImpl(ISettingsService settingsService) {
			this.settingsService = settingsService;

			var sect = settingsService.GetOrCreateSection(SETTINGS_GUID);
			AutoStart = sect.Attribute<bool?>(nameof(AutoStart)) ?? AutoStart;
			Port = sect.Attribute<int?>(nameof(Port)) ?? Port;
			BindAddress = sect.Attribute<string>(nameof(BindAddress)) ?? BindAddress;
			EnableStreamableHttp = sect.Attribute<bool?>(nameof(EnableStreamableHttp)) ?? EnableStreamableHttp;
			EnableLegacySse = sect.Attribute<bool?>(nameof(EnableLegacySse)) ?? EnableLegacySse;
			AuthToken = sect.Attribute<string>(nameof(AuthToken)) ?? AuthToken;
			ValidateOrigin = sect.Attribute<bool?>(nameof(ValidateOrigin)) ?? ValidateOrigin;
			EnableEditing = sect.Attribute<bool?>(nameof(EnableEditing)) ?? EnableEditing;
			MaxResponseCharacters = sect.Attribute<int?>(nameof(MaxResponseCharacters)) ?? MaxResponseCharacters;

			PropertyChanged += OnSettingChanged;
		}

		void OnSettingChanged(object? sender, PropertyChangedEventArgs e) {
			var sect = settingsService.RecreateSection(SETTINGS_GUID);
			sect.Attribute(nameof(AutoStart), AutoStart);
			sect.Attribute(nameof(Port), Port);
			sect.Attribute(nameof(BindAddress), BindAddress);
			sect.Attribute(nameof(EnableStreamableHttp), EnableStreamableHttp);
			sect.Attribute(nameof(EnableLegacySse), EnableLegacySse);
			sect.Attribute(nameof(AuthToken), AuthToken);
			sect.Attribute(nameof(ValidateOrigin), ValidateOrigin);
			sect.Attribute(nameof(EnableEditing), EnableEditing);
			sect.Attribute(nameof(MaxResponseCharacters), MaxResponseCharacters);
		}
	}
}
