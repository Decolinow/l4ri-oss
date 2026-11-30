# Lari.Samples.GovernedTools.McpServer

A tiny Model Context Protocol server over stdio for the [governed tools example](../../docs/examples/governed-tools.md). It reads one JSON-RPC message per line on standard input and answers on standard output: `initialize`, `tools/list` and `tools/call` (and ignores notifications). It has two synthetic tools, `get_warehouse_stock` and `reserve_stock`. It reads no files, no network and no environment, and has no package dependencies.

The example registers it as a managed MCP server with the command `dotnet` and the path of this project's library as the argument. The library starts it without a shell and with a clean environment. The host must list the executable in `Integrations:Mcp:AllowedCommands` (the example sets it to `dotnet` in code); the default allows nothing.

This server speaks only the parts of MCP that the library's client uses. It is not a general MCP implementation.
