// Drives Claude Code from Node.js with the Claude Agent SDK: sends a prompt, prints what the
// agent says and which tools it uses as it works, then the result, cost and session id.
//
//   npm install                (once, in this folder: installs the SDK from package.json)
//   node drive-claude.mjs "What does this project do?"
//   node drive-claude.mjs --cwd C:\path\to\repo "Find the TODOs in src"
//   node drive-claude.mjs --edit "Add a summary comment to the top of README.md"
//   node drive-claude.mjs --resume <session id> "And which of those matter most?"
//
// Options:
//   --cwd <dir>        folder the agent works in (default: the current one)
//   --edit             let it edit files too (default: read-only)
//   --resume <id>      continue an earlier session, with everything it already knows
//   --model <name>     a model alias or id (default: Claude Code's own default)
//   --max-turns <n>    stop after this many agent turns (default: 20)
//
// Authentication: set ANTHROPIC_API_KEY (from the Claude Console). Without it, the Claude Code
// that the SDK runs uses whatever credentials it finds on this machine.

import { query } from "@anthropic-ai/claude-agent-sdk";

const args = parseArgs(process.argv.slice(2));
if (!args.prompt) {
  console.error('Usage: node drive-claude.mjs [--cwd dir] [--edit] [--resume id] [--model name] [--max-turns n] "prompt"');
  process.exit(2);
}

// Read-only unless --edit: these are the only built-in tools the agent gets, and in "dontAsk"
// mode anything that would need a person's approval is refused instead of waiting for one.
const tools = args.edit ? ["Read", "Glob", "Grep", "Edit", "Write"] : ["Read", "Glob", "Grep"];

// Ctrl+C stops the agent cleanly instead of leaving the Claude Code process behind.
const abortController = new AbortController();
process.on("SIGINT", () => {
  console.error("\nStopping...");
  abortController.abort();
});

const run = query({
  prompt: args.prompt,
  options: {
    cwd: args.cwd ?? process.cwd(),
    tools,
    allowedTools: tools, // pre-approved, so nothing stops to ask
    permissionMode: args.edit ? "acceptEdits" : "dontAsk",
    maxTurns: args.maxTurns,
    model: args.model,
    resume: args.resume,
    abortController,
  },
});

let exitCode = 1;
let lastText = ""; // the result usually repeats the agent's last words; they are shown once
try {
  for await (const message of run) {
    switch (message.type) {
      case "system":
        if (message.subtype === "init") {
          // apiKeySource "none" means no API key: Claude Code's own login is used.
          console.log(dim(`[session ${message.session_id} · ${message.model} · ${message.cwd} · API key: ${message.apiKeySource}]`));
        }
        break;

      case "assistant":
        for (const block of message.message.content) {
          if (block.type === "text" && block.text.trim()) {
            console.log(block.text);
            lastText = block.text.trim();
          } else if (block.type === "tool_use") {
            console.log(dim(`→ ${block.name} ${describeInput(block.input)}`));
          }
        }
        break;

      case "result":
        exitCode = report(message);
        break;
    }
  }
} catch (error) {
  console.error(abortController.signal.aborted ? "Stopped." : `Failed: ${error.message ?? error}`);
}

process.exit(exitCode);

/** Prints how the run ended; returns the exit code. */
function report(result) {
  if (result.subtype === "success") {
    if (result.result.trim() !== lastText) {
      console.log(dim("─".repeat(60)));
      console.log(result.result);
    }
  } else {
    // error_max_turns, error_during_execution, error_max_budget_usd, ...
    console.error(`The agent stopped: ${result.subtype}`);
    for (const error of result.errors ?? []) {
      console.error(`  ${error}`);
    }
  }

  if (result.permission_denials?.length) {
    console.error(`${result.permission_denials.length} tool call(s) refused (try --edit if it needed to change files).`);
  }

  const seconds = (result.duration_ms / 1000).toFixed(1);
  console.log(dim(`[${result.num_turns} turns · ${seconds} s · about $${result.total_cost_usd.toFixed(4)} · continue with --resume ${result.session_id}]`));
  return result.subtype === "success" && !result.is_error ? 0 : 1;
}

/** A tool call's main argument, for one line of output. */
function describeInput(input) {
  const main = input.file_path ?? input.pattern ?? input.path ?? input.command ?? "";
  return String(main).slice(0, 100);
}

function dim(text) {
  return process.stdout.isTTY ? `\x1b[2m${text}\x1b[0m` : text;
}

function parseArgs(argv) {
  const parsed = { maxTurns: 20 };
  const rest = [];
  for (let i = 0; i < argv.length; i++) {
    switch (argv[i]) {
      case "--cwd": parsed.cwd = argv[++i]; break;
      case "--edit": parsed.edit = true; break;
      case "--resume": parsed.resume = argv[++i]; break;
      case "--model": parsed.model = argv[++i]; break;
      case "--max-turns": parsed.maxTurns = Number(argv[++i]); break;
      default: rest.push(argv[i]);
    }
  }
  parsed.prompt = rest.join(" ").trim();
  return parsed;
}
