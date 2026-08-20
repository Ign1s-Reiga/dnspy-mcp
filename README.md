# dnSpy MCP Server

A dnSpyEx extension that runs an [MCP](https://modelcontextprotocol.io) server inside dnSpy and
exposes the assemblies you currently have open as tools an LLM can call: list them, search them,
decompile them, dump their IL.

Both HTTP transports are served from one listener:

| Transport | Endpoint | Spec revision |
|---|---|---|
| Streamable HTTP | `POST`/`GET`/`DELETE` `http://127.0.0.1:5170/mcp` | 2025-03-26 and later |
| HTTP+SSE (legacy) | `GET /sse` + `POST /messages` | 2024-11-05 |
| Status | `GET /health` | — |

Protocol versions `2025-06-18`, `2025-03-26` and `2024-11-05` are all accepted; whichever the
client asks for in `initialize` is echoed back.

## Build

Requires the .NET 10 SDK. dnSpyEx 6.6 (net-win64) is a self-contained `net10.0` app, so the
extension targets `net10.0-windows` and references the DLLs straight out of the installation.

```
dotnet build -c Release
```

The build drops `DnSpyMCP.Extension.x.dll` next to the sources, which is exactly where dnSpy looks
for it (`Extensions\<folder>\<name>.x.dll`). Restart dnSpy and the extension loads. Everything
else — `obj`, intermediate output — stays under `build\`, deep enough that dnSpy's extension scan
never sees a stray `.x.dll`.

If the sources live somewhere other than `<dnSpy>\bin\Extensions\`, point the build at the
installation:

```
dotnet build -c Release /p:DnSpyBinDir=C:\path\to\dnSpy-net-win64\bin\
```

## Using it

The server starts automatically when dnSpy finishes loading. The **MCP** menu has Start / Stop /
Restart, a "Copy Endpoint URL" item, and a status dialog; **Options → MCP Server** has the
settings. Everything the server does is logged to the **MCP Server** pane of the Output window.

Connect from Claude Code:

```
claude mcp add --transport http dnspy http://127.0.0.1:5170/mcp
```

or, in an `mcp.json` / `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "dnspy": {
      "type": "http",
      "url": "http://127.0.0.1:5170/mcp"
    }
  }
}
```

A client that only speaks stdio can front it with `npx mcp-remote http://127.0.0.1:5170/mcp`.
To poke at it by hand:

```
curl http://127.0.0.1:5170/health
curl -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' \
     http://127.0.0.1:5170/mcp
```

## Tools

| Tool | What it does |
|---|---|
| `list_assemblies` | Everything open in dnSpy, with paths and versions. Start here. |
| `load_assembly` | Opens a `.dll`/`.exe` from disk. |
| `list_namespaces` | Namespaces and type counts. |
| `list_types` | Types, filtered by namespace and name, paged. |
| `list_members` | Methods, fields, properties, events and nested types of one type, with metadata tokens. |
| `search_members` | Substring or regex search over type and member names across assemblies. |
| `decompile_type` | Decompiles a whole type. |
| `decompile_method` | Decompiles one method, picked by name+overload or by metadata token. |
| `get_method_il` | Raw CIL listing from the metadata: offsets, opcodes, operands, locals, handlers. |
| `list_decompilers` | The decompiler back-ends available for the `language` argument. |

### Write tools

These mutate the module **in memory**; nothing reaches disk until `save_module`. All of them are
gated on the "Allow assembly editing" setting.

| Tool | What it does |
|---|---|
| `patch_method_csharp` | Recompiles a method body from C#. **Start here.** |
| `patch_method_il` | Replaces a whole method body from a CIL listing. |
| `set_il_instruction` | Rewrites one instruction in place, keeping the instruction count. |
| `nop_il_range` | Blanks a range of instructions to `nop`, in place. |
| `set_method_return_constant` | Rewrites a method to immediately return a constant. |
| `save_module` | Writes a module back to disk, keeping a one-time `.bak`. |
| `list_pending_edits` | Shows the in-memory changes not yet saved. |

`patch_method_csharp` is the one to reach for. Pass the statements only; the declaring type's own
members are in scope on `this`, private ones included, along with public members of every assembly
the target references:

```
patch_method_csharp  type=MainController  method=OnBrickStopped  code="
  this.checking = true;
  foreach (BrickPart part in this.currentBrick.parts) {
      if ((int)(this.currentBrick.brickPos.y + part.pos.y) <= 0) {
          this.ShowEndGame(this.gameMode == GameMode.CLASSIC_MODE, true);
          return;
      }
  }
  this.CheckAndClear();
"
```

dnSpy compiles C# the same way, but the half that merges the compiled code back into the target
module (`ModuleImporter`) is `internal` to dnSpy.AsmEditor and unreachable from an extension. So
this takes a different route: it generates a **mirror** of the declaring type where every field,
property, method and nested enum is redeclared as `public` with a stub body, compiles the patch
against that with Roslyn, then lifts the resulting method body across. Because the mirror keeps the
original namespace and name, every reference the compiler emits has the same full name as the real
member and maps back one-for-one; anything outside the target module is imported normally.

Two consequences worth knowing:

- **The mirror is the whole world.** Members it cannot spell in C# are absent, so the compile fails
  rather than producing something wrong. That rules out generic declaring types, generic methods,
  nested types (which is what async and iterator state machines are), and constructors. Those still
  need `patch_method_il`. Non-enum nested types are reported as a warning.
- **Metadata references are the target's own dependency closure**, walked from its assembly
  references, not everything dnSpy has open. That matters: dnSpy's own .NET 10 core library sits in
  the same process as the game's .NET Framework `mscorlib`, and with two assemblies defining
  `System.Object` Roslyn cannot choose a core library at all, leaving every predefined type
  undefined.

For the IL tools, the intended loop is read-modify-write: `get_method_il` prints a listing whose member operands are
metadata tokens (`call 0x0A00012F // System.Void Foo::Bar()`), and that listing is exactly what
`patch_method_il` accepts back. Every write tool returns the method's new IL so the result can be
checked immediately, and `decompile_method` on the patched method is a good second opinion — it
will render your IL back as C#.

Three things that will bite you otherwise:

- **Offsets shift after every edit.** Changing a 1-byte instruction to a 5-byte one moves everything
  after it. Either re-read the listing between edits, or apply edits from the **highest offset to
  the lowest**, since an edit at offset X only moves offsets above X.
- **`patch_method_il` refuses methods that have exception handlers**, because replacing the body
  would drop them and emit invalid IL. That covers every `try`/`catch`/`foreach` and every async
  state machine. Use the in-place tools there: they mutate the existing instruction objects, so
  branches and handlers keep pointing at the right places.
- **Keep the evaluation stack balanced.** `nop_il_range` will happily delete a `ldarg.0` and leave
  you with a method that fails verification. Count pushes and pops across the range you touch.

Editing an async method means editing its state machine, not the method you see in the decompiler —
`TetrisEndState.Enter` lives in `TetrisEndState/<Enter>d__9.MoveNext`, which `list_members`
(`kinds=nestedTypes`) will point you at.

`save_module` overwrites the file the module was loaded from. dnSpy holds assemblies with
memory-mapped I/O, which normally makes that impossible; the tool releases the mapping first
(`IInternalPEImage.UnsafeDisableMemoryMappedIO`) so the write can land. Writing into
`C:\Program Files` needs dnSpy started as administrator — otherwise the tool reports the access
error and suggests `outputPath` instead.

Every tool that takes an `assembly` argument accepts the assembly's simple name, its module name or
its file name, and searches everything when you omit it. Bad arguments and lookup misses come back
as tool results with `isError: true` and a message explaining how to narrow the query — the model
can recover from those without a round trip through the protocol error path.

## Settings

Options → MCP Server:

- **Auto-start** — start with dnSpy (default on).
- **Bind address / port** — `127.0.0.1:5170` by default.
- **Streamable HTTP / HTTP+SSE** — either transport can be turned off.
- **Bearer token** — when set, requests need `Authorization: Bearer <token>` (or `?access_token=`).
- **Validate Origin** — rejects requests carrying a non-local `Origin` header.
- **Max response chars** — cap on a single tool's output, so one huge type can't blow the context
  window. Truncation is announced in the text.
- **Allow assembly editing** — gates every write tool. Reading is harmless; patching method bodies
  and overwriting files is not.

Changing any of these restarts a running server.

### Security

The server hands out decompiled source for every assembly open in dnSpy, and it has no
authentication by default. That is fine on loopback and nowhere else.

- Origin validation is on by default, which is what stops a web page in your browser from driving
  the server through DNS rebinding.
- Binding anything other than `127.0.0.1`/`localhost` needs either an elevated dnSpy or a one-time
  URL reservation; the error message tells you the exact `netsh http add urlacl` command. If you do
  bind beyond loopback, set a bearer token.

## Layout

```
DnSpyMCP.Extension.csproj    references dnSpy's DLLs, deploys the built .x.dll next to the sources
Directory.Build.props        DnSpyBinDir + keeps build output out of dnSpy's extension scan
TheExtension.cs              IExtension entry point; ties the server's lifetime to the app's
MainMenuCommands.cs          the MCP menu
Protocol/                    JSON-RPC envelopes, MCP types, method dispatch
Transport/                   HttpListener host, both transports, sessions, SSE, logging
Tools/                       IMcpTool + the read and write tool implementations
Host/IlAssembler.cs          CIL assembler for the write tools
Host/DnSpyWorkspace.cs       everything the tools need from dnSpy, incl. UI-thread marshalling
Settings/                    persisted settings and the options page
tests/SmokeTest/             transport + protocol regression test
```

## Adding a tool

Drop a class into `Tools/`. MEF discovers it, and it shows up in `tools/list` on the next restart:

```csharp
[Export(typeof(IMcpTool))]
sealed class MyTool : McpToolBase {
    [ImportingConstructor]
    MyTool(DnSpyWorkspace workspace, McpSettings settings) : base(workspace, settings) { }

    public override string Name => "my_tool";
    public override string Description => "Explain when a model should reach for this.";
    public override JsonObject InputSchema => Schema.Object(
        ("type", Schema.String("Type name."), true));

    public override async Task<CallToolResult> ExecuteAsync(JsonElement args, CancellationToken ct) {
        var type = await Workspace.FindTypeAsync(Args.GetString(args, "assembly"),
                                                 Args.GetRequiredString(args, "type"));
        return CallToolResult.Json(MetadataJson.Type(type));
    }
}
```

Two rules worth knowing: read dnSpy's document list through `Workspace.OnUIThreadAsync` (it's owned
by the UI thread), and run decompilation inside `Task.Run` so a big type doesn't freeze the window.
`McpToolException` is the way to report a bad argument — it reaches the model as an error result
rather than a protocol failure.

## Tests

```
cd tests\SmokeTest
dotnet run -c Release
```

Compiles the protocol and transport sources against a stub tool, binds a real listener on port
5199, and drives both transports over HTTP: the initialize handshake and session headers,
notifications answering 202, batching, malformed JSON, unknown sessions, SSE framing and stream
takeover on reconnect, the legacy endpoint handshake, origin rejection, bearer auth, and
stop/restart. Exits non-zero on any failure. The tools themselves need a live dnSpy process and
aren't covered here.

## License

GPL-3.0-or-later. See [LICENSE](LICENSE).

This is an extension for [dnSpyEx](https://github.com/dnSpyEx/dnSpy), which is GPL-3.0, and it
compiles against dnSpy's own contract assemblies. Matching its license keeps the combination
unambiguous.
