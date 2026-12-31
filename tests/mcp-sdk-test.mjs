// Protocol smoke test: drives the Visual Studio bridge's /mcp/v2 endpoint with the exact
// MCP client library DeepSeek Harness uses, so the handshake, tool listing and a tool
// call are verified against a real client rather than a hand-rolled approximation.
//
// Usage: node mcp-sdk-test.mjs <port> <token>

import { Client } from '@modelcontextprotocol/client';
import { StreamableHTTPClientTransport } from '@modelcontextprotocol/client';

const port = process.argv[2];
const token = process.argv[3];
if (!port || !token) {
  console.error('usage: node mcp-sdk-test.mjs <port> <token>');
  process.exit(2);
}

const transport = new StreamableHTTPClientTransport(new URL(`http://127.0.0.1:${port}/mcp/v2`), {
  requestInit: { headers: { 'x-dsh-vs-authorization': token, 'x-dsh-vs-cwd': encodeURIComponent(process.cwd()) } },
});

const client = new Client({ name: 'mcp-sdk-test', version: '1.0.0' });

function report(label, fn) {
  return fn().then(
    (value) => console.log(`OK   ${label}  ${value}`),
    (error) => {
      process.exitCode = 1;
      console.error(`FAIL ${label}  ${error.message}`);
    },
  );
}

try {
  await report('connect', async () => {
    await client.connect(transport);
    return 'connected';
  });

  const listed = await client.listTools();
  const names = listed.tools.map(t => t.name);
  if (!names.length) throw new Error('No tools registered');
  console.log(`OK   tools/list  ${names.length} tool(s): ${names.join(', ')}`);
  for (const tool of listed.tools) {
    // Discover actions but never execute one as part of a transport probe.
    if (tool.annotations?.readOnlyHint !== true) {
      console.log('SKIP action or unclassified tool ' + tool.name);
      continue;
    }
    // Semantic calls need symbols from a known solution. The live fixture
    // exercises them with concrete arguments and expected source positions.
    if (tool.inputSchema?.required?.length) {
      console.log(`SKIP tools/call ${tool.name}  run search-vs.test.mjs on the fixture`);
      continue;
    }
    await report(`tools/call ${tool.name}`, async () => {
      const result = await client.callTool({ name: tool.name, arguments: {} });
      const text = (result.content || []).map((c) => c.text ?? '').join(' ');
      if (result.isError) throw new Error(text.slice(0, 300));
      return text.slice(0, 300);
    });
  }

  await client.close();
} catch (error) {
  console.log('FAIL fatal  ' + error.message);
  process.exit(1);
}
