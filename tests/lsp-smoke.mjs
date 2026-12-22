#!/usr/bin/env node

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  rmSync,
  statSync,
  watch,
  writeFileSync,
} from "node:fs";
import os from "node:os";
import path from "node:path";
import process from "node:process";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath, pathToFileURL } from "node:url";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPOSITORY_ROOT = path.resolve(SCRIPT_DIR, "..");
const DEFAULT_BRIDGE = path.join(
  REPOSITORY_ROOT,
  "ShaderTools.Bridge",
  "bin",
  "Release",
  "net472",
  "ShaderTools.Bridge.exe",
);
const DEFAULT_SERVER = path.join(
  REPOSITORY_ROOT,
  "ShaderTools.VisualStudio",
  "Server",
  "shader-language-server.exe",
);
const REQUEST_TIMEOUT_MS = 15_000;
const DIAGNOSTIC_TIMEOUT_MS = 20_000;
const EXIT_TIMEOUT_MS = 7_000;

function parseArguments(argv) {
  const options = {
    bridge: DEFAULT_BRIDGE,
    server: DEFAULT_SERVER,
    serverOnly: false,
    settings: undefined,
    parent: undefined,
    formatDirectory: undefined,
  };

  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === "--server-only") {
      options.serverOnly = true;
      continue;
    }
    if (argument === "--help" || argument === "-h") {
      console.log(`Usage: node tests/lsp-smoke.mjs [options]

Options:
  --bridge PATH           Bridge executable (default: Release/net472 build)
  --server PATH           shader-language-server executable (default: bundled server)
  --settings PATH         Optional user settings JSON passed to the bridge
  --parent PID            Optional parent process ID passed to the bridge
  --format-directory DIR  Directory containing clang-format
  --server-only           Characterize the backend directly, bypassing the bridge
  --help                  Show this help`);
      process.exit(0);
    }
    if (!["--bridge", "--server", "--settings", "--parent", "--format-directory"].includes(argument)) {
      throw new Error(`Unknown argument: ${argument}`);
    }
    if (index + 1 >= argv.length) {
      throw new Error(`${argument} requires a value`);
    }
    const key = {
      "--bridge": "bridge",
      "--server": "server",
      "--settings": "settings",
      "--parent": "parent",
      "--format-directory": "formatDirectory",
    }[argument];
    const value = argv[++index];
    options[key] = key === "parent" ? value : path.resolve(value);
  }
  return options;
}

function findClangFormatDirectory() {
  const executable = process.platform === "win32" ? "clang-format.exe" : "clang-format";
  const candidates = [];
  for (const item of (process.env.PATH ?? "").split(path.delimiter)) {
    if (item) candidates.push(item.replace(/^"|"$/g, ""));
  }

  if (process.platform === "win32") {
    const programFiles = process.env.ProgramFiles ?? "C:\\Program Files";
    candidates.push(path.join(programFiles, "LLVM", "bin"));
    const visualStudioRoot = path.join(programFiles, "Microsoft Visual Studio");
    if (existsSync(visualStudioRoot)) {
      for (const version of safeDirectories(visualStudioRoot)) {
        for (const edition of safeDirectories(path.join(visualStudioRoot, version))) {
          candidates.push(
            path.join(visualStudioRoot, version, edition, "VC", "Tools", "Llvm", "x64", "bin"),
            path.join(visualStudioRoot, version, edition, "VC", "Tools", "Llvm", "bin"),
          );
        }
      }
    }
  }

  return candidates.find((directory) => existsSync(path.join(directory, executable)));
}

function safeDirectories(directory) {
  try {
    return readdirSync(directory).filter((entry) => {
      try {
        return statSync(path.join(directory, entry)).isDirectory();
      } catch {
        return false;
      }
    });
  } catch {
    return [];
  }
}

function timeoutPromise(milliseconds, description) {
  let timer;
  const promise = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error(`Timed out after ${milliseconds} ms: ${description}`)), milliseconds);
  });
  return { promise, cancel: () => clearTimeout(timer) };
}

async function runChildProcess(command, args, spawnOptions, milliseconds, description) {
  const child = spawn(command, args, {
    ...spawnOptions,
    windowsHide: true,
    stdio: ["ignore", "pipe", "pipe"],
  });
  let stdout = "";
  let stderr = "";
  child.stdout.on("data", (chunk) => { stdout += chunk.toString("utf8"); });
  child.stderr.on("data", (chunk) => { stderr += chunk.toString("utf8"); });
  const completed = new Promise((resolve, reject) => {
    child.once("error", reject);
    child.once("exit", (code, signal) => resolve({ code, signal, stdout, stderr }));
  });
  const timeout = timeoutPromise(milliseconds, description);
  try {
    return await Promise.race([completed, timeout.promise]);
  } catch (error) {
    if (!child.killed) child.kill();
    throw error;
  } finally {
    timeout.cancel();
  }
}

function findFrameworkCompiler() {
  if (process.platform !== "win32") return undefined;
  const windows = process.env.WINDIR ?? "C:\\Windows";
  return [
    path.join(windows, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"),
    path.join(windows, "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe"),
  ].find(existsSync);
}

async function compileBlockingClangFormat(directory) {
  const compiler = findFrameworkCompiler();
  if (!compiler) throw new SkipTest("the .NET Framework C# compiler was not found");
  mkdirSync(directory, { recursive: true });
  const sourcePath = path.join(directory, "BlockingClangFormat.cs");
  const executablePath = path.join(directory, "clang-format.exe");
  writeFileSync(sourcePath, `using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

internal static class BlockingClangFormat
{
    private static int Main(string[] args)
    {
        if (Array.Exists(args, value => value == "--version"))
        {
            Console.WriteLine("clang-format version Shader Tools lifecycle test");
            return 0;
        }

        string marker = Environment.GetEnvironmentVariable("SHADER_TOOLS_FORMATTER_MARKER");
        if (String.IsNullOrEmpty(marker)) return 2;
        File.WriteAllText(marker, Process.GetCurrentProcess().Id.ToString());
        using (var gate = new ManualResetEvent(false)) gate.WaitOne();
        return 0;
    }
}
`);
  const result = await runChildProcess(
    compiler,
    ["/nologo", "/target:exe", `/out:${executablePath}`, sourcePath],
    { cwd: directory },
    15_000,
    "blocking clang-format fixture compilation",
  );
  assert.equal(result.code, 0, `cannot compile blocking clang-format fixture:\n${result.stdout}${result.stderr}`);
  assert.ok(existsSync(executablePath), "blocking clang-format fixture executable was not created");
  return executablePath;
}

function waitForPidMarker(markerPath, milliseconds) {
  const readMarker = () => {
    try {
      const pid = Number(readFileSync(markerPath, "utf8").trim());
      return Number.isInteger(pid) && pid > 0 ? pid : undefined;
    } catch {
      return undefined;
    }
  };
  const existing = readMarker();
  if (existing) return Promise.resolve(existing);

  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      watcher.close();
      reject(new Error(`Timed out after ${milliseconds} ms waiting for formatter PID marker`));
    }, milliseconds);
    const watcher = watch(path.dirname(markerPath), () => {
      const pid = readMarker();
      if (!pid) return;
      clearTimeout(timer);
      watcher.close();
      resolve(pid);
    });
    watcher.once("error", (error) => {
      clearTimeout(timer);
      watcher.close();
      reject(error);
    });
  });
}

async function waitForPidExit(pid, milliseconds) {
  assert.ok(Number.isInteger(pid) && pid > 0, `invalid owned process PID ${pid}`);
  const script = `try { $target = [System.Diagnostics.Process]::GetProcessById(${pid}); if (-not $target.WaitForExit(${milliseconds})) { exit 3 } } catch [System.ArgumentException] { exit 0 }`;
  const result = await runChildProcess(
    "powershell.exe",
    ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script],
    {},
    milliseconds + 2_000,
    `owned PID ${pid} exit`,
  );
  assert.equal(result.code, 0, `owned PID ${pid} did not exit within ${milliseconds} ms: ${result.stderr}`);
}

class LspConnection {
  constructor(command, args, spawnOptions) {
    this.command = command;
    this.args = args;
    this.nextId = 1;
    this.sequence = 0;
    this.buffer = Buffer.alloc(0);
    this.pending = new Map();
    this.notifications = [];
    this.notificationWaiters = new Set();
    this.stderr = "";
    this.serverPids = new Set();
    this.exitResult = undefined;

    this.child = spawn(command, args, {
      ...spawnOptions,
      windowsHide: true,
      stdio: ["pipe", "pipe", "pipe"],
    });
    this.exitPromise = new Promise((resolve) => {
      this.child.once("exit", (code, signal) => {
        this.exitResult = { code, signal };
        const error = new Error(
          `${path.basename(command)} exited before completing LSP work (code ${code}, signal ${signal}).\n${this.stderr}`,
        );
        for (const pending of this.pending.values()) pending.reject(error);
        this.pending.clear();
        for (const waiter of this.notificationWaiters) waiter.reject(error);
        this.notificationWaiters.clear();
        resolve(this.exitResult);
      });
    });
    this.child.stdout.on("data", (chunk) => this.onStdout(chunk));
    this.child.stderr.on("data", (chunk) => {
      const text = chunk.toString("utf8");
      this.stderr = (this.stderr + text).slice(-64 * 1024);
      for (const match of this.stderr.matchAll(/shader-language-server[^\r\n]*\(PID (\d+)\)/gi)) {
        this.serverPids.add(Number(match[1]));
      }
    });
    this.child.once("error", (error) => {
      this.stderr += `${error.stack ?? error}\n`;
    });
  }

  marker() {
    return this.sequence;
  }

  send(message) {
    if (!this.child.stdin.writable) {
      throw new Error(`Cannot write to ${path.basename(this.command)}; stdin is closed.`);
    }
    const body = Buffer.from(JSON.stringify(message), "utf8");
    const header = Buffer.from(`Content-Length: ${body.length}\r\n\r\n`, "ascii");
    this.child.stdin.write(Buffer.concat([header, body]));
  }

  notify(method, params = {}) {
    this.send({ jsonrpc: "2.0", method, params });
  }

  request(method, params = {}, milliseconds = REQUEST_TIMEOUT_MS) {
    const id = this.nextId++;
    const timeout = timeoutPromise(milliseconds, `${method} response`);
    const response = new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.send({ jsonrpc: "2.0", id, method, params });
    });
    return Promise.race([response, timeout.promise]).finally(() => {
      timeout.cancel();
      this.pending.delete(id);
    });
  }

  waitForNotification(method, predicate, afterSequence, milliseconds = REQUEST_TIMEOUT_MS) {
    const existing = this.notifications.find(
      (entry) => entry.sequence > afterSequence && entry.message.method === method && predicate(entry.message.params),
    );
    if (existing) return Promise.resolve(existing.message.params);

    const timeout = timeoutPromise(milliseconds, `${method} notification`);
    let waiter;
    const result = new Promise((resolve, reject) => {
      waiter = { method, predicate, afterSequence, resolve, reject };
      this.notificationWaiters.add(waiter);
    });
    return Promise.race([result, timeout.promise]).finally(() => {
      timeout.cancel();
      this.notificationWaiters.delete(waiter);
    });
  }

  onStdout(chunk) {
    this.buffer = Buffer.concat([this.buffer, chunk]);
    while (true) {
      const headerEnd = this.buffer.indexOf("\r\n\r\n");
      if (headerEnd < 0) return;
      const header = this.buffer.subarray(0, headerEnd).toString("ascii");
      const lengths = [...header.matchAll(/^Content-Length:\s*(\d+)\s*$/gim)];
      if (lengths.length !== 1) {
        this.failProtocol(new Error(`Invalid LSP header from server: ${JSON.stringify(header)}`));
        return;
      }
      const bodyLength = Number(lengths[0][1]);
      const messageEnd = headerEnd + 4 + bodyLength;
      if (this.buffer.length < messageEnd) return;
      const body = this.buffer.subarray(headerEnd + 4, messageEnd);
      this.buffer = this.buffer.subarray(messageEnd);
      try {
        this.onMessage(JSON.parse(body.toString("utf8")));
      } catch (error) {
        this.failProtocol(new Error(`Invalid JSON from server: ${error.message}`));
        return;
      }
    }
  }

  failProtocol(error) {
    for (const pending of this.pending.values()) pending.reject(error);
    this.pending.clear();
    for (const waiter of this.notificationWaiters) waiter.reject(error);
    this.notificationWaiters.clear();
    if (!this.child.killed) this.child.kill();
  }

  onMessage(message) {
    if (Object.hasOwn(message, "id") && !Object.hasOwn(message, "method")) {
      const pending = this.pending.get(message.id);
      if (!pending) return;
      if (message.error) {
        pending.reject(new Error(`LSP ${message.error.code}: ${message.error.message}`));
      } else {
        pending.resolve(message.result);
      }
      return;
    }

    if (Object.hasOwn(message, "id") && message.method) {
      this.handleServerRequest(message);
      return;
    }

    if (message.method) {
      const entry = { sequence: ++this.sequence, message };
      this.notifications.push(entry);
      if (this.notifications.length > 500) this.notifications.shift();
      for (const waiter of [...this.notificationWaiters]) {
        if (
          entry.sequence > waiter.afterSequence &&
          message.method === waiter.method &&
          waiter.predicate(message.params)
        ) {
          this.notificationWaiters.delete(waiter);
          waiter.resolve(message.params);
        }
      }
    }
  }

  handleServerRequest(message) {
    let result;
    switch (message.method) {
      case "workspace/configuration":
        result = (message.params?.items ?? []).map((item) => configurationForSection(item.section));
        break;
      case "textDocument/shaderVariant":
        result = { shaderVariant: activeVariant };
        break;
      case "window/workDoneProgress/create":
        result = null;
        break;
      default:
        this.send({
          jsonrpc: "2.0",
          id: message.id,
          error: { code: -32601, message: `Test client does not handle ${message.method}` },
        });
        return;
    }
    this.send({ jsonrpc: "2.0", id: message.id, result });
  }

  async waitForExit(milliseconds = EXIT_TIMEOUT_MS) {
    if (this.exitResult) return this.exitResult;
    const timeout = timeoutPromise(milliseconds, `${path.basename(this.command)} process exit`);
    try {
      return await Promise.race([this.exitPromise, timeout.promise]);
    } finally {
      timeout.cancel();
    }
  }

  terminate() {
    if (!this.child.killed && !this.exitResult) this.child.kill();
  }
}

function configurationForSection(section) {
  if (!section || section === "shader-validator") return serverConfiguration;
  if (!section.startsWith("shader-validator.")) return null;
  let value = serverConfiguration;
  for (const part of section.slice("shader-validator.".length).split(".")) value = value?.[part];
  return value ?? null;
}

function uriFor(filePath) {
  return pathToFileURL(filePath).href;
}

function positionAt(text, needle, offset = 0) {
  const absolute = text.indexOf(needle);
  assert.notEqual(absolute, -1, `Could not find ${JSON.stringify(needle)} in fixture text`);
  const target = absolute + offset;
  const prefix = text.slice(0, target);
  const lines = prefix.split("\n");
  return { line: lines.length - 1, character: lines.at(-1).replace(/\r$/, "").length };
}

function completionItems(response) {
  if (Array.isArray(response)) return response;
  return response?.items ?? [];
}

function diagnosticItems(response) {
  if (!response) return [];
  if (Array.isArray(response.items)) return response.items;
  if (Array.isArray(response.relatedDocuments?.items)) return response.relatedDocuments.items;
  return [];
}

function flattenDocumentSymbols(symbols) {
  const flattened = [];
  for (const symbol of symbols ?? []) {
    flattened.push(symbol);
    if (symbol.children) flattened.push(...flattenDocumentSymbols(symbol.children));
  }
  return flattened;
}

function locationUris(response) {
  if (!response) return [];
  const locations = Array.isArray(response) ? response : [response];
  return locations.map((location) => location.targetUri ?? location.uri).filter(Boolean);
}

function isProcessAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    if (error.code === "EPERM") return true;
    throw error;
  }
}

async function assertProjectServersExited(connection) {
  assert.ok(connection.serverPids.size > 0, "the bridge did not report starting a project server");
  const bridgePid = connection.child.pid;
  assert.ok(Number.isInteger(bridgePid) && bridgePid > 0);
  const script = `
$ErrorActionPreference = 'Stop'
$deadline = [DateTime]::UtcNow.AddSeconds(3)
do {
  $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=${bridgePid}")
  if ($children.Count -eq 0) { exit 0 }
  Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $deadline)
Write-Output ('Surviving project server PIDs: ' + ($children.ProcessId -join ', '))
exit 1`;
  const result = await runChildProcess("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script],
    {}, 10_000, "project server shutdown check");
  assert.equal(result.code, 0, result.stdout + result.stderr);
}

const options = parseArguments(process.argv.slice(2));
if (!existsSync(options.server)) throw new Error(`Server executable not found: ${options.server}`);
if (!options.serverOnly && !existsSync(options.bridge)) throw new Error(`Bridge executable not found: ${options.bridge}`);
if (options.settings && !existsSync(options.settings)) throw new Error(`Settings file not found: ${options.settings}`);

const clangFormatDirectory = options.formatDirectory ?? findClangFormatDirectory();
const temporaryRoot = mkdtempSync(path.join(os.tmpdir(), "Shader Tools Ω workspace "));
const shaderDirectory = path.join(temporaryRoot, "Шейдеры with spaces");
const includeDirectory = path.join(temporaryRoot, "includes with spaces");
mkdirSync(shaderDirectory, { recursive: true });
mkdirSync(includeDirectory, { recursive: true });

const configurationPath = path.join(temporaryRoot, ".shadertools.json");
const sharedPath = path.join(includeDirectory, "shared ü.glsl");
const sharedHlslPath = path.join(includeDirectory, "shared ü.hlsli");
const featurePath = path.join(shaderDirectory, "features ü.frag.glsl");
const diagnosticPath = path.join(shaderDirectory, "unicode edit ü.frag.glsl");
const hlslPath = path.join(shaderDirectory, "compute shader ü.frag.hlsl");

const serverConfiguration = {
  includes: [includeDirectory],
  defines: {},
  validate: true,
  symbols: true,
  symbolDiagnostics: false,
  validateConfig: true,
  automaticVariantDiscovery: false,
  experimentalMacroExpansion: false,
  severity: "hint",
  trace: { server: "off" },
  hlsl: {
    enabled: true,
    shaderModel: "ShaderModel6_8",
    version: "V2021",
    enable16bitTypes: false,
    spirv: false,
  },
  glsl: {
    enabled: true,
    targetClient: "Vulkan1_3",
    spirvVersion: "SPIRV1_6",
  },
  wgsl: { enabled: false },
};

writeFileSync(configurationPath, `${JSON.stringify({ ...serverConfiguration, includes: ["includes with spaces"] }, null, 2)}\n`);
writeFileSync(
  sharedPath,
  `#ifndef SHARED_COLOR_INCLUDED
#define SHARED_COLOR_INCLUDED
vec4 sharedColor() {
    return vec4(0.25, 0.5, 0.75, 1.0);
}
#endif
`,
);

const featureText = `#version 450
#extension GL_GOOGLE_include_directive : require
#include "shared ü.glsl"

layout(location = 0) out vec4 outColor;
vec3 localTint = vec3(0.5, 0.75, 1.0);

float computeLocal(float value) {
    return value * 2.0;
}

void helperScope() {
    if (localTint.x > 0.0) {
        outColor = vec4(localTint, 1.0);
    }
}

void main() {
    float sampleValue = computeLocal(1.0);
    vec3 normalizedTint = normalize(localTint);
    outColor = sharedColor() + vec4(normalizedTint * sampleValue, 0.0);
}
`;
writeFileSync(featurePath, featureText);

const diagnosticInvalidText = `#version 450
layout(location = 0) out vec4 outColor;
void main() { /* 😀 юникод */ outColor = vec4(1.0) }
`;
writeFileSync(diagnosticPath, diagnosticInvalidText);

writeFileSync(sharedHlslPath, "float4 includedTint() { return float4(1.0, 0.8, 0.6, 1.0); }\n");
const hlslInvalidText = `#include "shared ü.hlsli"
float4 localShade(float2 uv) {
    return float4(uv, 0.25, 1.0)
}

float4 main(float4 position : SV_Position) : SV_Target0 {
    return localShade(position.xy) * includedTint();
}
`;
const hlslValidText = hlslInvalidText.replace("float4(uv, 0.25, 1.0)\n", "float4(uv, 0.25, 1.0);\n");
writeFileSync(hlslPath, hlslInvalidText);

let activeVariant = null;
let connection;
let initialized = false;
let initializeCapabilities = {};
let shutdownSent = false;
let passed = 0;
let failed = 0;
let skipped = 0;
const failures = [];

class SkipTest extends Error {}

async function runTest(name, action) {
  try {
    await action();
    passed += 1;
    console.log(`PASS ${name}`);
  } catch (error) {
    if (error instanceof SkipTest) {
      skipped += 1;
      console.log(`SKIP ${name}: ${error.message}`);
      return;
    }
    failed += 1;
    failures.push({ name, error });
    console.error(`FAIL ${name}: ${error.message}`);
  }
}

function openDocument(filePath, languageId, version, text) {
  const effectiveLanguageId = options.serverOnly && languageId.startsWith("shader-tools-")
    ? languageId.slice("shader-tools-".length)
    : languageId;
  connection.notify("textDocument/didOpen", {
    textDocument: { uri: uriFor(filePath), languageId: effectiveLanguageId, version, text },
  });
}

function closeDocument(filePath) {
  connection.notify("textDocument/didClose", { textDocument: { uri: uriFor(filePath) } });
}

async function pullDiagnostics(filePath) {
  const response = await connection.request("textDocument/diagnostic", {
    textDocument: { uri: uriFor(filePath) },
    identifier: null,
    previousResultId: null,
  });
  return diagnosticItems(response);
}

async function main() {
  const environment = { ...process.env };
  if (clangFormatDirectory) {
    environment.PATH = `${clangFormatDirectory}${path.delimiter}${environment.PATH ?? ""}`;
  }

  let command;
  let args;
  if (options.serverOnly) {
    command = options.server;
    args = [
      "--stdio",
      "--glsl",
      "--hlsl",
      "--cwd",
      temporaryRoot,
      "--config",
      JSON.stringify({ ...serverConfiguration, hlsl: { ...serverConfiguration.hlsl, enabled: undefined }, glsl: { ...serverConfiguration.glsl, enabled: undefined }, wgsl: undefined }),
    ];
  } else {
    command = options.bridge;
    args = ["--server", options.server, "--workspace", temporaryRoot];
    if (options.settings) args.push("--settings", options.settings);
    if (options.parent) args.push("--parent", options.parent);
    if (clangFormatDirectory) args.push("--format-directory", clangFormatDirectory);
  }

  console.log(`MODE ${options.serverOnly ? "server-only" : "bridge"}`);
  console.log(`WORKSPACE ${temporaryRoot}`);
  console.log(`SERVER ${options.server}`);
  console.log(`CLANG_FORMAT ${clangFormatDirectory ?? "not found"}`);
  connection = new LspConnection(command, args, { cwd: temporaryRoot, env: environment });

  await runTest("initialize advertises GLSL/HLSL language features", async () => {
    const rootUri = uriFor(temporaryRoot);
    const result = await connection.request("initialize", {
      processId: process.pid,
      clientInfo: { name: "shader-tools-lsp-smoke", version: "1" },
      rootPath: temporaryRoot,
      rootUri,
      workspaceFolders: [{ uri: rootUri, name: path.basename(temporaryRoot) }],
      capabilities: {
        general: { positionEncodings: ["utf-16"] },
        workspace: { configuration: false, workspaceFolders: true },
        textDocument: {
          completion: { completionItem: { labelDetailsSupport: true } },
          publishDiagnostics: { relatedInformation: true, tagSupport: { valueSet: [1, 2] } },
          foldingRange: { lineFoldingOnly: true },
        },
      },
    });
    const capabilities = result?.capabilities ?? {};
    initializeCapabilities = capabilities;
    assert.equal(capabilities.diagnosticProvider, undefined, "VS must receive diagnostics through a single channel");
    assert.ok(capabilities.textDocumentSync, "incremental synchronization was not advertised");
    assert.ok(capabilities.completionProvider, "completion was not advertised");
    assert.ok(capabilities.hoverProvider, "hover was not advertised");
    assert.ok(capabilities.signatureHelpProvider, "signature help was not advertised");
    assert.ok(capabilities.definitionProvider, "definition was not advertised");
    assert.ok(capabilities.documentSymbolProvider, "document symbols were not advertised");
    assert.ok(capabilities.workspaceSymbolProvider, "workspace symbols were not advertised");
    assert.ok(capabilities.foldingRangeProvider, "folding ranges were not advertised");
    connection.notify("initialized", {});
    initialized = true;
  });

  await runTest("GLSL diagnostics clear after a UTF-16 incremental edit", async () => {
    const uri = uriFor(diagnosticPath);
    let marker = connection.marker();
    openDocument(diagnosticPath, "shader-tools-glsl", 1, diagnosticInvalidText);
    const invalid = await connection.waitForNotification(
      "textDocument/publishDiagnostics",
      (params) => params.uri === uri && params.diagnostics.length > 0,
      marker,
      DIAGNOSTIC_TIMEOUT_MS,
    ).catch((error) => {
      throw new Error(`waiting for invalid GLSL diagnostics: ${error.message}`);
    });
    assert.ok(invalid.diagnostics.some((diagnostic) => diagnostic.severity === 1), "expected a GLSL compiler error");
    if (!options.serverOnly) {
      const mirrored = await connection.waitForNotification("shaderTools/diagnostics", (params) => params.uri === uri,
        marker, DIAGNOSTIC_TIMEOUT_MS);
      assert.deepEqual(mirrored, invalid, "native editor diagnostic mirror changed the UTF-16 payload");
    }

    const line = diagnosticInvalidText.split("\n")[2];
    const insertionCharacter = line.lastIndexOf(" }") + 1;
    assert.ok(insertionCharacter > 0, "fixture insertion point was not found");
    assert.notEqual(
      insertionCharacter,
      Buffer.byteLength(line.slice(0, insertionCharacter), "utf8"),
      "fixture must exercise a non-ASCII UTF-16 position",
    );
    marker = connection.marker();
    connection.notify("textDocument/didChange", {
      textDocument: { uri, version: 2 },
      contentChanges: [
        {
          range: {
            start: { line: 2, character: insertionCharacter },
            end: { line: 2, character: insertionCharacter },
          },
          rangeLength: 0,
          text: ";",
        },
      ],
    });
    const valid = await connection.waitForNotification(
      "textDocument/publishDiagnostics",
      (params) => params.uri === uri && params.diagnostics.length === 0,
      marker,
      DIAGNOSTIC_TIMEOUT_MS,
    ).catch((error) => {
      const observed = connection.notifications
        .filter((entry) => entry.sequence > marker && entry.message.method === "textDocument/publishDiagnostics")
        .map((entry) => entry.message.params);
      throw new Error(`waiting for cleared GLSL diagnostics: ${error.message}; observed ${JSON.stringify(observed)}`);
    });
    assert.deepEqual(valid.diagnostics, []);
    closeDocument(diagnosticPath);
  });

  await runTest("GLSL completion contains local symbols and intrinsics", async () => {
    openDocument(featurePath, "shader-tools-glsl", 1, featureText);
    const response = await connection.request("textDocument/completion", {
      textDocument: { uri: uriFor(featurePath) },
      position: positionAt(featureText, "normalizedTint =", 0),
      context: { triggerKind: 1 },
    });
    const labels = new Set(completionItems(response).map((item) => item.label));
    assert.ok(labels.has("localTint"), `localTint missing from ${labels.size} completion items`);
    assert.ok(labels.has("normalize"), `normalize intrinsic missing from ${labels.size} completion items`);
  });

  await runTest("GLSL hover and signature help resolve local functions", async () => {
    const hover = await connection.request("textDocument/hover", {
      textDocument: { uri: uriFor(featurePath) },
      position: positionAt(featureText, "computeLocal(1.0)", 2),
    });
    const hoverText = JSON.stringify(hover?.contents ?? hover);
    assert.match(hoverText, /computeLocal/);

    const signature = await connection.request("textDocument/signatureHelp", {
      textDocument: { uri: uriFor(featurePath) },
      position: positionAt(featureText, "computeLocal(1.0)", "computeLocal(".length),
      context: { triggerKind: 1, isRetrigger: false },
    });
    assert.ok(signature?.signatures?.length > 0, "signature help returned no signatures");
    assert.ok(signature.signatures.some((item) => item.label.includes("computeLocal")), "local function signature missing");
  });

  await runTest("GLSL array length has no parameters even inside a uint constructor", async () => {
    if (options.serverOnly) throw new SkipTest("method signature recovery is provided by the Bridge");
    const file = path.join(shaderDirectory, "length.comp");
    const text = [
      "#version 460 core",
      "layout(local_size_x=1) in;",
      "layout(std430,binding=0) buffer Swarm { vec4 points[]; };",
      "void main() {",
      "  int n = points.length();",
      "  /* 🌍 */ uint count = uint(points.length());",
      "  float distance = length(vec3(1.0));",
      "}",
    ].join("\r\n");
    openDocument(file, "shader-tools-glsl", 1, text);
    try {
      const signature = (prefix, source = text) => connection.request("textDocument/signatureHelp", {
        textDocument: { uri: uriFor(file) }, position: positionAt(source, prefix, prefix.length),
        context: { triggerKind: 1, isRetrigger: false },
      });
      for (const prefix of ["points.length(", "uint(points.length("]) {
        const help = await signature(prefix);
        assert.deepEqual(help?.signatures?.map(s => s.label.trim()), ["int length()"]);
        assert.deepEqual(help.signatures[0].parameters, []);
      }
      const free = await signature("distance = length(");
      assert.ok(free?.signatures?.some(s => /\blength\s*\(/.test(s.label) && s.parameters?.length === 1), JSON.stringify(free));

      // Some engines supply the buffer declaration separately from the compute entry point.
      const start = text.indexOf("void main");
      const body = text.slice(start);
      writeFileSync(file, body);
      connection.notify("textDocument/didChange", {
        textDocument: { uri: uriFor(file), version: 2 }, contentChanges: [{ text: body }],
      });
      activeVariant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "compute", defines: {}, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant, sources: [{ text: text.slice(0, start) }, file] });
      const split = await signature("uint(points.length(", body);
      assert.equal(split?.signatures?.[0]?.label, "int length()");
    } finally {
      if (activeVariant) connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(file);
    }
  });

  await runTest("composed GLSL keeps texture names before conditional parameters", async () => {
    if (options.serverOnly) throw new SkipTest("live programs are provided by the Bridge");
    const file = path.join(shaderDirectory, "wrapped parameters.frag");
    const header = [
      "#version 460 core",
      "#define RESOURCE(t) sampler2D t",
      "#define USE_HISTORY 0",
      "vec4 combine(RESOURCE(colorTex), RESOURCE(blendTex)",
      "#if USE_HISTORY",
      ", RESOURCE(previousTex)",
      "#endif",
      ") { return texture(colorTex, vec2(0)) + texture(blendTex, vec2(0)); }",
    ].join("\n");
    const text = "layout(binding=0) uniform sampler2D imageA;\nlayout(binding=1) uniform sampler2D imageB;\n" +
      "layout(location=0) out vec4 result;\nvoid main() { /* 🌊 */ result = combine(imageA, imageB); }\n";
    writeFileSync(file, text);
    openDocument(file, "shader-tools-glsl", 1, text);
    try {
      const textDocument = { uri: uriFor(file) };
      activeVariant = { url: textDocument.uri, shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant, sources: [{ text: header }, file] });
      const hints = await connection.request("textDocument/inlayHint", {
        textDocument, range: { start: { line: 0, character: 0 }, end: { line: 4, character: 0 } },
      });
      const position = positionAt(text, "imageB)");
      const at = p => hints.find(h => h.position.line === p.line && h.position.character === p.character)?.label;
      assert.equal(at(positionAt(text, "imageA,")), "colorTex:");
      assert.equal(at(position), "blendTex:");
      const hover = await connection.request("textDocument/hover", { textDocument, position: positionAt(text, "combine(", 1) });
      assert.match(hover.contents.value, /combine\(RESOURCE\(colorTex\), RESOURCE\(blendTex\)\)/);
      const help = await connection.request("textDocument/signatureHelp", {
        textDocument, position, context: { triggerKind: 1, isRetrigger: false },
      });
      assert.deepEqual(help.signatures[0].parameters.map(p => p.label), ["colorTex", "blendTex"]);
      assert.equal(help.activeParameter, 1);
      const commented = text.replace("imageA, imageB", "imageA, // вес, 🎨\r\n    imageB");
      connection.notify("textDocument/didChange", {
        textDocument: { ...textDocument, version: 2 }, contentChanges: [{ text: commented }],
      });
      const continued = await connection.request("textDocument/signatureHelp", {
        textDocument, position: positionAt(commented, "imageB)"), context: { triggerKind: 1, isRetrigger: false },
      });
      assert.deepEqual(continued.signatures[0].parameters.map(p => p.label), ["colorTex", "blendTex"]);
      assert.equal(continued.activeParameter, 1);
    } finally {
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(file);
    }
  });

  await runTest("parameter hints update call sites after signature edits and survive unfinished code", async () => {
    const hintsPath = path.join(shaderDirectory, "parameter hints.frag.glsl");
    const original = [
      "#version 450",
      "float scale(float amount) { return amount; }",
      "void main() {",
      "    float first = scale(1.0);",
      "    float second = scale(2.0);",
      "}",
      "",
    ].join("\n");
    writeFileSync(hintsPath, original);
    openDocument(hintsPath, "shader-tools-glsl", 1, original);
    const uri = uriFor(hintsPath);
    const readHints = async (text) => {
      const lines = text.split("\n");
      const hints = await connection.request("textDocument/inlayHint", {
        textDocument: { uri },
        range: { start: { line: 0, character: 0 }, end: { line: lines.length - 1, character: lines.at(-1).length } },
      });
      assert.ok(Array.isArray(hints), "expected an inlay hint response");
      return hints.filter((hint) => hint.position.line === 3 || hint.position.line === 4)
        .map((hint) => typeof hint.label === "string" ? hint.label : hint.label.map((part) => part.value).join(""));
    };
    assert.deepEqual(await readHints(original), ["amount:", "amount:"]);

    const renamed = original.replaceAll("amount", "value");
    connection.notify("textDocument/didChange", {
      textDocument: { uri, version: 2 },
      contentChanges: [{
        range: { start: { line: 1, character: 0 }, end: { line: 1, character: original.split("\n")[1].length } },
        text: "float scale(float value) { return value; }",
      }],
    });
    assert.deepEqual(await readHints(renamed), ["value:", "value:"]);

    const unfinished = renamed.replace("\n}\n", "\n    float editing =\n}\n");
    connection.notify("textDocument/didChange", {
      textDocument: { uri, version: 3 },
      contentChanges: [{ text: unfinished }],
    });
    assert.deepEqual(await readHints(unfinished), ["value:", "value:"]);
    closeDocument(hintsPath);
  });

  await runTest("completion supplies parameter signatures while a call is still open", async () => {
    const partialPath = path.join(shaderDirectory, "partial arguments.frag.glsl");
    const text = "#version 450\nfloat custom(float first, int second) { return first; }\nvoid main() {\ncustom(3.3, 2\n}\n";
    writeFileSync(partialPath, text);
    openDocument(partialPath, "shader-tools-glsl", 1, text);
    const response = await connection.request("textDocument/completion", {
      textDocument: { uri: uriFor(partialPath) },
      position: { line: text.split("\n").length - 1, character: 0 },
      context: { triggerKind: 1 },
    });
    const items = completionItems(response);
    const declaration = (name) => {
      const documentation = items.find((item) => item.label === name)?.documentation;
      const markdown = typeof documentation === "string" ? documentation : documentation?.value;
      assert.ok(markdown?.startsWith("```"), `${name} has no fenced signature documentation`);
      return markdown.slice(markdown.indexOf("\n") + 1, markdown.indexOf("```", 3));
    };
    assert.match(declaration("custom"), /custom\(float first, int second\)/);
    assert.match(declaration("mix"), /mix\([^)]*\bx\b[^)]*\by\b[^)]*\ba\b/);
    closeDocument(partialPath);
  });

  await runTest("goto definition resolves a symbol declared in a configured include", async () => {
    const response = await connection.request("textDocument/definition", {
      textDocument: { uri: uriFor(featurePath) },
      position: positionAt(featureText, "sharedColor() +", 2),
    });
    const targets = locationUris(response);
    assert.ok(targets.length > 0, "definition returned no locations");
    if (!options.serverOnly) {
      for (const location of [response].flat()) {
        assert.ok(location.uri && location.range?.start, "Peek needs a Location when definition.linkSupport is absent");
        assert.equal(location.targetUri, undefined);
      }
    }
    assert.ok(
      targets.some((target) => decodeURIComponent(target).toLowerCase() === decodeURIComponent(uriFor(sharedPath)).toLowerCase()),
      `definition did not target ${uriFor(sharedPath)}: ${targets.join(", ")}`,
    );
  });

  await runTest("F12 inside a GLSL macro follows a function into an unsaved program source", async () => {
    if (options.serverOnly) throw new SkipTest("macro navigation is provided by the Bridge");
    const file = path.join(shaderDirectory, "sample.frag");
    const header = path.join(shaderDirectory, "encoding.glsl");
    const declaration = "/* 色 */ vec3 encode(vec3 x) { return x; }\r\n";
    const prefix = "#version 460 core\r\n" + declaration;
    const body = "// 🌍 encode(x)\r\n#define SAMPLE(x) vec4(encode(x), 1.0)\r\n" +
      "layout(location=0) out vec4 color;\r\nvoid main(){ color = SAMPLE(vec3(1.0)); }\r\n";
    const textDocument = { uri: uriFor(file) };
    const check = async (text, dest, expected) => {
      const result = await connection.request("textDocument/definition", {
        textDocument, position: positionAt(text, "encode(x),", 2),
      });
      const [target] = [result].flat();
      assert.ok(target, JSON.stringify(result));
      assert.equal(fileURLToPath(target.targetUri ?? target.uri).toLowerCase(), dest.toLowerCase());
      const range = target.targetSelectionRange ?? target.range;
      assert.deepEqual(range.start, positionAt(expected, "encode(vec3"));
      assert.deepEqual(range.end, positionAt(expected, "encode(vec3", "encode".length));
    };
    writeFileSync(file, body);
    writeFileSync(header, declaration);
    openDocument(file, "shader-tools-glsl", 1, prefix + body);
    try {
      await check(prefix + body, file, prefix);
      connection.notify("textDocument/didChange", { textDocument: { ...textDocument, version: 2 }, contentChanges: [{ text: body }] });
      activeVariant = { url: textDocument.uri, shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant, sources: [{ text: "#version 460 core" }, header, file] });
      await check(body, header, declaration);
      const edited = "// moved\r\n\r\n" + declaration;
      openDocument(header, "shader-tools-glsl", 1, edited);
      try { await check(body, header, edited); }
      finally { closeDocument(header); }
    } finally {
      if (activeVariant) connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(file);
    }
  });

  await runTest("goto definition opens the quoted GLSL include path", async () => {
    const response = await connection.request("textDocument/definition", {
      textDocument: { uri: uriFor(featurePath) },
      position: positionAt(featureText, "shared ü.glsl", 8),
    });
    assert.ok(locationUris(response).some((target) =>
      decodeURIComponent(target).toLowerCase() === decodeURIComponent(uriFor(sharedPath)).toLowerCase()),
      "the include filename did not resolve to its header");
  });

  await runTest("document and workspace symbols include shader declarations", async () => {
    const documentSymbols = await connection.request("textDocument/documentSymbol", {
      textDocument: { uri: uriFor(featurePath) },
    });
    const documentNames = new Set(flattenDocumentSymbols(documentSymbols).map((symbol) => symbol.name));
    assert.ok(documentNames.has("main"), "main missing from document symbols");
    assert.ok(documentNames.has("computeLocal"), "computeLocal missing from document symbols");

    const workspaceSymbols = await connection.request("workspace/symbol", { query: "computeLocal" });
    assert.ok(workspaceSymbols?.some((symbol) => symbol.name === "computeLocal"), "computeLocal missing from workspace symbols");
  });

  await runTest("large GLSL document with includes and branches answers interactive requests", async () => {
    const largePath = path.join(shaderDirectory, "large.frag");
    const functions = Array.from({ length: 120 }, (_, i) => `float helper${i}(float amount)\n{\n#if LARGE_ENABLED\n    return amount * 2.0;\n#else\n    return amount;\n#endif\n}\n`).join("\n");
    const text = '#version 450\n#extension GL_GOOGLE_include_directive : require\n#include "shared ü.glsl"\nlayout(location = 0) out vec4 largeColor;\n' + functions + '\nvoid main() { largeColor = vec4(sharedColor(), helper119(1.0)); }\n';
    writeFileSync(largePath, text);
    openDocument(largePath, "shader-tools-glsl", 1, text);
    const started = Date.now();
    const [definition, signature, symbols] = await Promise.all([
      connection.request("textDocument/definition", { textDocument: { uri: uriFor(largePath) }, position: positionAt(text, "sharedColor(),", 2) }),
      connection.request("textDocument/signatureHelp", { textDocument: { uri: uriFor(largePath) }, position: positionAt(text, "helper119(1.0)", "helper119(".length), context: { triggerKind: 1, isRetrigger: false } }),
      connection.request("textDocument/documentSymbol", { textDocument: { uri: uriFor(largePath) } }),
    ]);
    assert.ok(locationUris(definition).some(uri => decodeURIComponent(uri).toLowerCase() === decodeURIComponent(uriFor(sharedPath)).toLowerCase()));
    assert.ok(signature?.signatures?.some(item => item.label.includes("helper119")));
    assert.ok(symbols.some(item => item.name === "helper119"));
    console.log(`INFO ${text.split("\n").length} GLSL lines: definition/signature/symbols completed in ${Date.now() - started} ms`);
    closeDocument(largePath);
  });

  await runTest("definition and hover make progress during a sustained stream of requests", async () => {
    if (options.serverOnly) throw new SkipTest("request scheduling is provided by the Bridge");
    const textDocument = { uri: uriFor(featurePath) };
    let sent = 0;
    const definition = connection.request("textDocument/definition", {
      textDocument, position: positionAt(featureText, "sharedColor() +", 2),
    }).then(result => ({ result, sent }));
    const hovers = Array.from({ length: 16 }, async (_, index) => {
      await delay((index + 1) * 90);
      sent++;
      const result = await connection.request("textDocument/hover", {
        textDocument, position: positionAt(featureText, "computeLocal(1.0)", 2),
      });
      return { result, sent };
    });
    const [target, replies] = await Promise.all([definition, Promise.all(hovers)]);
    assert.ok(target.sent < hovers.length, "definition waited until hover traffic stopped");
    assert.ok(replies[4].sent < hovers.length, "hover replies stalled during continuous traffic");
    assert.ok(locationUris(target.result).some(uri => fileURLToPath(uri).toLowerCase() === sharedPath.toLowerCase()));
    for (const { result } of replies) assert.match(JSON.stringify(result), /computeLocal/);
  });

  await runTest("include inspection uses the analyzed context and current unsaved document", async () => {
    if (options.serverOnly) throw new SkipTest("inspection is provided by the Bridge");
    const context = await connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(featurePath) } });
    assert.equal(context.documentVersion, 1);
    const report = await connection.request("shaderTools/preprocessor", { textDocument: { uri: uriFor(featurePath) }, context });
    assert.equal(report.version, 1);
    assert.ok(report.includes.some(edge => edge.status === "resolved" && edge.target.toLowerCase() === sharedPath.toLowerCase()));
    const staleContext = { ...context, documentVersion: 0 };
    await assert.rejects(connection.request("shaderTools/preprocessor", { textDocument: { uri: uriFor(featurePath) }, context: staleContext }), /changed/);
  });

  await runTest("include diagnostics offer a version-checked configuration action", async () => {
    if (options.serverOnly) throw new SkipTest("configuration action is provided by the Bridge");
    const actionPath = path.join(shaderDirectory, "missing-include.frag");
    const actionText = '#version 450\n#extension GL_GOOGLE_include_directive : require\n#include "unavailable-header.glsl"\nvoid main() {}\n';
    writeFileSync(actionPath, actionText);
    const uri = uriFor(actionPath);
    const marker = connection.marker();
    openDocument(actionPath, "shader-tools-glsl", 1, actionText);
    await connection.waitForNotification("textDocument/publishDiagnostics", params => params.uri === uri && params.diagnostics.length > 0, marker);
    const diagnostics = await pullDiagnostics(actionPath);
    assert.ok(diagnostics.some(item => item.severity === 1 && item.range.start.line === 2));
    const actions = await connection.request("textDocument/codeAction", { textDocument: { uri }, range: { start: { line: 2, character: 0 }, end: { line: 2, character: 35 } }, context: { diagnostics, only: ["quickfix"] } });
    assert.equal(actions.length, 1);
    assert.equal(actions[0].command.command, "shaderTools.openConfiguration");
    const commandMarker = connection.marker();
    await connection.request("workspace/executeCommand", actions[0].command);
    const opened = await connection.waitForNotification("shaderTools/openConfiguration", () => true, commandMarker);
    assert.equal(decodeURIComponent(opened.uri), decodeURIComponent(uriFor(configurationPath)));
    connection.notify("textDocument/didChange", { textDocument: { uri, version: 2 }, contentChanges: [{ text: "#version 450\nvoid main() {}\n" }] });
    await assert.rejects(connection.request("workspace/executeCommand", actions[0].command), /changed/);
    closeDocument(actionPath);
  });

  await runTest("parent workspace resolves nested GLSL and HLSL project settings independently", async () => {
    if (options.serverOnly) throw new SkipTest("configuration discovery is provided by the Bridge");
    const projects = ["project A", "project B"].map(name => path.join(temporaryRoot, "examples", name));
    const fixture = path.join(REPOSITORY_ROOT, "examples", "BasicShaders");
    const files = [".shadertools.json", "include/colors.glsl", "include/colors.hlsli", "shaders/triangle.frag", "shaders/triangle.ps.hlsl"];
    const openedDocuments = [];
    try {
      for (const project of projects) {
        for (const file of files) {
          const target = path.join(project, file);
          mkdirSync(path.dirname(target), { recursive: true });
          writeFileSync(target, readFileSync(path.join(fixture, file)));
        }
        if (project === projects[0]) {
          const config = path.join(project, ".shadertools.json");
          const settings = JSON.parse(readFileSync(config, "utf8"));
          settings.includes.push("optional-not-created");
          writeFileSync(config, JSON.stringify(settings));
        }
        for (const [file, language] of [["triangle.frag", "glsl"], ["triangle.ps.hlsl", "hlsl"]]) {
          const source = path.join(project, "shaders", file);
          openDocument(source, `shader-tools-${language}`, 1, readFileSync(source, "utf8"));
          openedDocuments.push(source);
        }
      }
      for (const source of openedDocuments) {
        const project = path.dirname(path.dirname(source));
        const context = await connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(source) } });
        assert.equal(context.configurationPath.toLowerCase(), path.join(project, ".shadertools.json").toLowerCase());
        const expectedPaths = [project, path.join(project, "include")];
        if (project === projects[0]) expectedPaths.push(path.join(project, "optional-not-created"));
        assert.deepEqual(context.includes.map(value => value.toLowerCase()), expectedPaths.map(value => value.toLowerCase()));
        assert.equal(context.defines.EXAMPLE_TINT, "1");
        const diagnostics = await pullDiagnostics(source);
        assert.ok(!diagnostics.some(item => item.severity === 1), JSON.stringify(diagnostics));
        const hlsl = source.endsWith("hlsl");
        const definition = await connection.request("textDocument/definition", {
          textDocument: { uri: uriFor(source) },
          position: positionAt(readFileSync(source, "utf8"), hlsl ? "ExampleTint(color)" : "exampleTint(vertexColor)", 3),
        });
        const header = uriFor(path.join(project, "include", hlsl ? "colors.hlsli" : "colors.glsl"));
        assert.ok(locationUris(definition).some(uri => decodeURIComponent(uri).toLowerCase() === decodeURIComponent(header).toLowerCase()), JSON.stringify(definition));
        const report = await connection.request("shaderTools/preprocessor", { textDocument: { uri: uriFor(source) }, context });
        assert.equal(report.configuration, context.configurationPath);
        assert.ok(report.includes.some(edge => edge.status === "resolved"));
      }

      const source = openedDocuments[0];
      const childConfig = path.join(projects[0], ".shadertools.json");
      const contextFor = () => connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(source) } });
      const before = await contextFor();
      const childSettings = JSON.parse(readFileSync(childConfig, "utf8"));
      childSettings.includes = ["../project B/include"];
      writeFileSync(childConfig, JSON.stringify(childSettings));
      connection.notify("workspace/didChangeConfiguration", { settings: {} });
      const after = await contextFor();
      assert.equal(after.documentVersion, 1);
      assert.deepEqual(after.includes.map(value => value.toLowerCase()), [projects[0].toLowerCase(), path.join(projects[1], "include").toLowerCase()]);
      await assert.rejects(connection.request("shaderTools/preprocessor", { textDocument: { uri: uriFor(source) }, context: before }), /changed/);

      writeFileSync(childConfig, "{ broken");
      connection.notify("workspace/didChangeConfiguration", { settings: {} });
      assert.deepEqual((await contextFor()).includes, after.includes, "partial JSON save lost last valid document settings");
      rmSync(childConfig);
      connection.notify("workspace/didChangeConfiguration", { settings: {} });
      const inherited = await contextFor();
      assert.equal(inherited.configurationPath.toLowerCase(), configurationPath.toLowerCase());
      assert.deepEqual(inherited.includes.map(value => value.toLowerCase()), [temporaryRoot.toLowerCase(), includeDirectory.toLowerCase()]);
    } finally {
      for (const source of openedDocuments) closeDocument(source);
    }
  });

  await runTest("two projects analyze one unsaved header with independent defines and a selected variant", async () => {
    if (options.serverOnly) throw new SkipTest("project context routing is provided by the Bridge");
    const directory = path.join(temporaryRoot, "shared-header projects");
    const common = path.join(directory, "shared");
    mkdirSync(common, { recursive: true });
    const header = path.join(common, "lighting.glsl");
    const diskHeader = "#if PROJECT == 1\nfloat projectA() { return 1.0; }\n#else\nfloat projectB() { return 2.0; }\n#endif\n";
    writeFileSync(header, diskHeader);
    const roots = ["A", "B"].map((name, index) => {
      const project = path.join(directory, name);
      mkdirSync(project);
      const config = path.join(project, ".shadertools.json");
      writeFileSync(config, JSON.stringify({ includes: ["../shared"], defines: { PROJECT: String(index + 1) } }));
      const source = path.join(project, "main.frag");
      const text = '#version 450\n#extension GL_GOOGLE_include_directive : require\n#include "lighting.glsl"\nvoid main() { /* 💡 */ float value = project' + name + '(); }\n';
      writeFileSync(source, text);
      return { source, config, text, name };
    });
    const contextFor = file => connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(file) } });
    const definitionFor = (file, text, name) => connection.request("textDocument/definition", {
      textDocument: { uri: uriFor(file) }, position: positionAt(text, name, 2),
    });
    for (const root of roots) openDocument(root.source, "shader-tools-glsl", 1, root.text);
    openDocument(header, "shader-tools-glsl", 1, diskHeader);
    try {
      activeVariant = { url: uriFor(roots[0].source), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment",
        defines: { PROJECT: "99", SELECTED_A: "1" }, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant });
      const before = await contextFor(roots[0].source);
      assert.equal(before.defines.PROJECT, "1");
      assert.equal(before.defines.SELECTED_A, "1");
      assert.equal((await contextFor(header)).configurationPath.toLowerCase(), roots[0].config.toLowerCase());
      const b = await contextFor(roots[1].source);
      assert.equal(b.defines.PROJECT, "2");
      assert.equal(b.defines.SELECTED_A, undefined);

      // An edit in the open shared header must reach both compiler sessions, even when a
      // different session owns navigation for the header tab.
      const headerEdit = "/* 🧭 ж */ float editorOnly() { return 3.0; }\n";
      const end = positionAt(diskHeader, "#endif", "#endif\n".length);
      connection.notify("textDocument/didChange", { textDocument: { uri: uriFor(header), version: 2 },
        contentChanges: [{ range: { start: end, end }, text: headerEdit }] });
      for (const root of roots) {
        const edit = positionAt(root.text, "(); }", 2);
        const addition = " + editorOnly()";
        connection.notify("textDocument/didChange", { textDocument: { uri: uriFor(root.source), version: 2 },
          contentChanges: [{ range: { start: edit, end: edit }, text: addition }] });
        root.text = root.text.replace("(); }", "()" + addition + "; }");
      }
      for (const root of roots) {
        const context = await contextFor(root.source);
        assert.equal(context.documentVersion, 2);
        assert.ok(context.dependencyTree.includes.some(edge => fileURLToPath(edge.url).toLowerCase() === header.toLowerCase()));
        const diagnostics = await pullDiagnostics(root.source);
        assert.ok(!diagnostics.some(item => item.severity === 1), root.name + ": " + JSON.stringify(diagnostics));
        for (const name of ["project" + root.name, "editorOnly"]) {
          const definition = await definitionFor(root.source, root.text, name);
          assert.ok(locationUris(definition).some(target => fileURLToPath(target).toLowerCase() === header.toLowerCase()),
            root.name + " definition of " + name + ": " + JSON.stringify(definition));
          const locations = Array.isArray(definition) ? definition : [definition];
          const location = locations.find(item => fileURLToPath(item.targetUri ?? item.uri).toLowerCase() === header.toLowerCase());
          const range = location.targetSelectionRange ?? location.range;
          assert.deepEqual(range.start, positionAt(diskHeader + headerEdit, name),
            root.name + " UTF-16 target selection for " + name);
        }
      }
      assert.equal((await contextFor(header)).documentVersion, 2);
      assert.equal(readFileSync(header, "utf8"), diskHeader);
    } finally {
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(header);
      for (const root of roots) closeDocument(root.source);
    }
  });

  await runTest("desktop program selection keeps GL_SPIRV undefined and applies variant defines", async () => {
    if (options.serverOnly) throw new SkipTest("program checks are provided by the Bridge");
    const dir = path.join(temporaryRoot, "desktop program");
    mkdirSync(dir);
    writeFileSync(path.join(dir, ".shadertools.json"), JSON.stringify({ glsl: { targetClient: "None", spirvVersion: "None" } }));
    const stage = path.join(dir, "bands.frag");
    const source = "#version 460 core\n#ifdef GL_SPIRV\n#error unexpected SPIR-V\n#endif\n#if BAND_COUNT != 8\n#error wrong band count\n#endif\nvoid main() {}\n";
    writeFileSync(stage, source);
    const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: { BAND_COUNT: "8" }, includes: [] };
    const encoded = variant.url.replace(/^file:\/\/\/([A-Za-z]):/, "file:///$1%3A");
    const { diagnostics } = await connection.request("shaderTools/checkProgram", {
      variant: { ...variant, url: encoded }, sources: [stage],
    });
    assert.ok(!diagnostics.some(d => d.severity === 1), JSON.stringify(diagnostics));
    openDocument(stage, "shader-tools-glsl", 1, source);
    try {
      activeVariant = variant;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: variant });
      const selected = await pullDiagnostics(stage);
      assert.ok(!selected.some(d => d.severity === 1), JSON.stringify(selected));
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      const automatic = await pullDiagnostics(stage);
      assert.ok(automatic.some(d => d.severity === 1 && d.message.includes("wrong band count")), JSON.stringify(automatic));
      assert.equal(readFileSync(stage, "utf8"), source);
    } finally {
      if (activeVariant) connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(stage);
    }
  });

  await runTest("desktop variants keep preamble diagnostics when opened and reload project defines", async () => {
    if (options.serverOnly) throw new SkipTest("desktop program diagnostics are provided by the Bridge");
    const dir = path.join(temporaryRoot, "desktop preamble");
    mkdirSync(dir);
    const settings = path.join(dir, ".shadertools.json");
    const stage = path.join(dir, "main.frag"), header = path.join(dir, "prefix.glsl");
    const configure = value => writeFileSync(settings, JSON.stringify({
      glsl: { targetClient: "None", spirvVersion: "None", preamble: "prefix.glsl" },
      defines: { ENABLE_TINT: value },
    }));
    configure("1");
    const source = "void main() {}\n";
    const prefix = "#version 460 core\n#if MODE == 2 && ENABLE_TINT\nfloat tint = missingTint;\n#endif\n";
    writeFileSync(stage, source);
    writeFileSync(header, prefix);
    openDocument(stage, "shader-tools-glsl", 1, source);
    try {
      activeVariant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: { MODE: "2" } };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant });
      await pullDiagnostics(stage);
      openDocument(header, "shader-tools-glsl", 1, prefix);
      const errors = async () => (await pullDiagnostics(header)).filter(d => d.severity === 1);
      const broken = await errors();
      assert.ok(broken.some(d => d.range.start.line === 2 && d.message.includes("missingTint")), JSON.stringify(broken));
      configure("0");
      connection.notify("workspace/didChangeWatchedFiles", { changes: [{ uri: uriFor(settings), type: 2 }] });
      assert.deepEqual(await errors(), []);
    } finally {
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(header);
      closeDocument(stage);
    }
  });

  await runTest("active programs share an editable GLSL header with distinct defines and UTF-16 navigation", async () => {
    if (options.serverOnly) throw new SkipTest("live programs are provided by the Bridge");
    const dir = path.join(temporaryRoot, "live programs");
    mkdirSync(dir);
    writeFileSync(path.join(dir, ".shadertools.json"), JSON.stringify({ glsl: { targetClient: "None", spirvVersion: "None" } }));
    const header = path.join(dir, "色.glsl"), tail = path.join(dir, "tail.glsl");
    const headerText = "#if LIGHT_MODE == 1\r\nconst float scale = 2.0;\r\n#else\r\nconst float scale = 3.0;\r\n#endif\r\n" +
      "/* 🧭 */ float shadeShared(float x) { return x * scale; }\r\nfloat adjust(float x);\r\n";
    writeFileSync(header, headerText);
    const implementation = "#ifndef STAGE_COMPLETE\n#error tail must follow stage\n#endif\nfloat adjust(float x) { return x; }\n";
    writeFileSync(tail, implementation);
    const stages = [1, 2].map(mode => {
      const file = path.join(dir, `lighting${mode}.frag`);
      const text = `#if LIGHT_MODE != ${mode}\n#error wrong program\n#endif\n` +
        "layout(location=0) out vec4 color;\nvoid main(){ /* 🌊 */ float v = shadeShared(1.0); color=vec4(adjust(v)); }\n#define STAGE_COMPLETE 1\n";
      writeFileSync(file, text);
      openDocument(file, "shader-tools-glsl", 1, text);
      return { file, text, mode };
    });
    const activate = stage => {
      activeVariant = { url: uriFor(stage.file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment",
        defines: { LIGHT_MODE: String(stage.mode) }, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", {
        shaderVariant: activeVariant, sources: [{ text: "#version 460 core" }, header, stage.file, tail],
      });
    };
    const edit = (version, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: uriFor(header), version }, contentChanges: [{ text }],
    });
    const errors = async file => (await pullDiagnostics(file)).filter(d => d.severity === 1);
    openDocument(header, "shader-tools-glsl", 1, headerText);
    try {
      const [first, second] = stages;
      activate(first);
      assert.deepEqual(await errors(first.file), []);
      const textDocument = { uri: uriFor(first.file) };
      const position = positionAt(first.text, "shadeShared", 2);
      const definition = await connection.request("textDocument/definition", { textDocument, position });
      const target = [definition].flat().find(d => d && fileURLToPath(d.targetUri ?? d.uri).toLowerCase() === header.toLowerCase());
      assert.ok(target, JSON.stringify(definition));
      assert.deepEqual((target.targetSelectionRange ?? target.range).start, positionAt(headerText, "shadeShared"));
      const hover = await connection.request("textDocument/hover", { textDocument, position });
      assert.match(JSON.stringify(hover?.contents ?? null), /shadeShared/);
      const hints = await connection.request("textDocument/inlayHint", {
        textDocument, range: { start: { line: 0, character: 0 }, end: { line: first.text.split("\n").length - 1, character: 0 } },
      });
      const argument = positionAt(first.text, "shadeShared(1.0)", "shadeShared(".length);
      assert.ok(hints.some(h => h.position.line === argument.line && h.position.character === argument.character &&
        JSON.stringify(h.label).includes("x")), JSON.stringify(hints));
      const hasSharedCompletion = async () => completionItems(await connection.request("textDocument/completion", {
        textDocument, position: positionAt(first.text, "shadeShared"), context: { triggerKind: 1 },
      })).some(item => item.label === "shadeShared");
      assert.equal(await hasSharedCompletion(), true, "missing shared function completion");
      const call = { textDocument, position: positionAt(first.text, "adjust(v)", 2) };
      const forward = await connection.request("textDocument/definition", call);
      const body = [forward].flat().find(d => d && fileURLToPath(d.targetUri ?? d.uri).toLowerCase() === tail.toLowerCase());
      assert.ok(body, JSON.stringify(forward));
      assert.deepEqual((body.targetSelectionRange ?? body.range).start, positionAt(implementation, "adjust"));
      assert.match(JSON.stringify(await connection.request("textDocument/hover", call)), /float adjust/);

      const marker = connection.marker();
      edit(2, headerText.replace("2.0", "missingScale"));
      await connection.waitForNotification("textDocument/publishDiagnostics", params =>
        params.uri === uriFor(header) && params.version === 2 &&
        params.diagnostics.some(d => d.range.start.line === 1 && d.message.includes("missingScale")),
        marker, DIAGNOSTIC_TIMEOUT_MS);
      const broken = await errors(header);
      assert.ok(broken.some(d => d.range.start.line === 1 && d.message.includes("missingScale")), JSON.stringify(broken));
      activate(second);
      assert.deepEqual(await errors(header), []);
      assert.deepEqual(await errors(second.file), []);
      activate(first);
      assert.ok((await errors(header)).some(d => d.message.includes("missingScale")));
      edit(3, headerText);
      assert.deepEqual(await errors(header), []);
      assert.deepEqual(await errors(first.file), []);
      writeFileSync(tail, "#error updated tail\n");
      const changed = () => connection.notify("workspace/didChangeWatchedFiles", { changes: [{ uri: uriFor(tail), type: 2 }] });
      changed();
      assert.ok((await errors(tail)).some(d => d.message.includes("updated tail")));
      writeFileSync(tail, implementation);
      changed();
      assert.deepEqual(await errors(tail), []);
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      assert.equal(await hasSharedCompletion(), false, "Automatic retained the shared function");
      assert.equal(readFileSync(header, "utf8"), headerText);
    } finally {
      if (activeVariant) connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      closeDocument(header);
      for (const stage of stages) closeDocument(stage.file);
    }
  });

  await runTest("simultaneous programs keep independent entry points and one owner for a shared file", async () => {
    if (options.serverOnly) throw new SkipTest("live programs are provided by the Bridge");
    const dir = path.join(temporaryRoot, "simultaneous programs");
    mkdirSync(dir);
    writeFileSync(path.join(dir, ".shadertools.json"), JSON.stringify({ glsl: { targetClient: "None", spirvVersion: "None" } }));
    const header = path.join(dir, "shared.glsl");
    const headerText = "#if MODE == 1\nfloat shade1() { return 1.0; }\n#else\nfloat shade2() { return 2.0; }\n#endif\n";
    writeFileSync(header, headerText);
    const external = path.join(dir, "engine.inc");
    writeFileSync(external, "const float engineValue = 1.0;\n");
    openDocument(header, "shader-tools-glsl", 1, headerText);
    const stages = [1, 2].map(mode => {
      const file = path.join(dir, `lighting${mode}.frag`);
      const text = `#version 460 core\n#if MODE != ${mode}\n#error wrong mode\n#endif\nvoid main() { float v = shade${mode}(); }\n`;
      writeFileSync(file, text);
      openDocument(file, "shader-tools-glsl", 1, text);
      const shaderVariant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment",
        defines: { MODE: String(mode) }, includes: [] };
      const sources = [{ file, toLine: 1 }, header, { file, fromLine: 2 }];
      if (mode === 2) sources.push(external);
      return { file, text, mode, program: { shaderVariant, sources } };
    });
    const [first, second] = stages;
    const activate = (current, other) => {
      activeVariant = current?.program.shaderVariant ?? null;
      const params = current ? { ...current.program } : { shaderVariant: null };
      if (other) params.otherPrograms = [other.program];
      connection.notify("textDocument/didChangeShaderVariant", params);
    };
    const edit = (version, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: uriFor(header), version }, contentChanges: [{ text }],
    });
    const errors = async file => (await pullDiagnostics(file)).filter(d => d.severity === 1);
    const context = file => connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(file) } });
    const published = (marker, file, version, match) => connection.waitForNotification("textDocument/publishDiagnostics",
      params => params.uri === uriFor(file) && params.version === version && match(params.diagnostics), marker, DIAGNOSTIC_TIMEOUT_MS);
    try {
      activate(second, first);
      for (const { file, text, mode } of stages) {
        assert.deepEqual(await errors(file), []);
        assert.equal((await context(file)).defines.MODE, String(mode));
        const definition = await connection.request("textDocument/definition", {
          textDocument: { uri: uriFor(file) }, position: positionAt(text, `shade${mode}`, 2),
        });
        const target = [definition].flat().find(d => d && fileURLToPath(d.targetUri ?? d.uri).toLowerCase() === header.toLowerCase());
        assert.ok(target, JSON.stringify(definition));
        assert.deepEqual((target.targetSelectionRange ?? target.range).start, positionAt(headerText, `shade${mode}`));
      }
      assert.equal((await context(header)).defines.MODE, "2");

      // The first program loses a function at its call site. Only the second sees a header error.
      const marker = connection.marker();
      edit(2, headerText.replace("shade1", "renamed").replace("2.0", "missingValue"));
      const missingFunction = items => items.some(d => d.severity === 1 && d.message.includes("shade1"));
      const missingValue = items => items.some(d => d.severity === 1 && d.message.includes("missingValue"));
      await Promise.all([published(marker, first.file, 1, missingFunction), published(marker, header, 2, missingValue)]);
      assert.ok(missingFunction(await errors(first.file)));
      assert.ok(missingValue(await errors(header)));
      for (const { sequence, message } of connection.notifications) {
        if (sequence > marker && message.method === "textDocument/publishDiagnostics" &&
            message.params.uri === uriFor(header) && message.params.version === 2) {
          assert.ok(missingValue(message.params.diagnostics), "a background program overwrote shared diagnostics");
        }
      }

      const switched = connection.marker();
      activate(first, second);
      await published(switched, header, 2, items => !items.some(d => d.severity === 1));
      assert.equal((await context(header)).defines.MODE, "1");
      assert.deepEqual(await errors(header), []);
      assert.equal((await context(second.file)).defines.MODE, "2");
      const restored = connection.marker();
      edit(3, headerText);
      await published(restored, first.file, 1, items => !items.some(d => d.severity === 1));
      for (const stage of stages) assert.deepEqual(await errors(stage.file), []);

      // Reload the older recipe after a disk edit outside the shader file watcher.
      writeFileSync(external, "#error disk edit\n");
      connection.notify("textDocument/didChangeShaderVariant", {
        ...first.program, otherPrograms: [{ ...second.program, refresh: true }],
      });
      assert.ok((await errors(external)).some(d => d.message.includes("disk edit")));
      assert.equal((await context(header)).defines.MODE, "1");

      activate(first);
      assert.ok((await errors(second.file)).some(d => d.message.includes("wrong mode")));
      assert.deepEqual(await errors(first.file), []);
      activate(null);
      assert.ok((await errors(first.file)).some(d => d.message.includes("wrong mode")));
    } finally {
      if (activeVariant) activate(null);
      closeDocument(header);
      for (const stage of stages) closeDocument(stage.file);
    }
  });

  await runTest("assembled shader maps an unsaved header error and clears it after undo", async () => {
    if (options.serverOnly) throw new SkipTest("program checks are provided by the Bridge");
    const dir = path.join(temporaryRoot, "assembled program");
    mkdirSync(dir);
    writeFileSync(path.join(dir, ".shadertools.json"), JSON.stringify({ glsl: { targetClient: "None", spirvVersion: "None" } }));
    const header = path.join(dir, "色.glsl"), stage = path.join(dir, "color.frag"), tail = path.join(dir, "tail.glsl");
    const headerText = "// 🌊\r\nfloat shade(float x);\r\nconst float scale = 2.0;\r\n";
    const stageText = "layout(location=0) out vec4 color;\nvoid main(){color=vec4(shade(scale));}\n#define STAGE_COMPLETE 1\n";
    const tailText = "#ifndef STAGE_COMPLETE\n#error tail must follow stage\n#endif\nfloat shade(float x){return x;}\n";
    const originals = [[header, headerText], [stage, stageText], [tail, tailText]];
    for (const [file, text] of originals) writeFileSync(file, text);
    const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
    const check = () => connection.request("shaderTools/checkProgram", { variant, sources: [{ text: "#version 460 core" }, header, stage, tail] });
    const edit = (version, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: uriFor(header), version }, contentChanges: [{ text }],
    });
    openDocument(header, "shader-tools-glsl", 1, headerText);
    try {
      const initial = await check();
      assert.ok(!initial.diagnostics.some(d => d.severity === 1), JSON.stringify(initial));
      edit(2, headerText.replace("2.0", "missingScale"));
      const broken = await check();
      assert.ok(broken.diagnostics.some(d => d.severity === 1 && d.file?.toLowerCase() === header.toLowerCase() &&
        d.line === 2 && d.message.includes("missingScale")), JSON.stringify(broken));
      edit(3, headerText);
      const restored = await check();
      assert.ok(!restored.diagnostics.some(d => d.severity === 1), JSON.stringify(restored));
      for (const [file, text] of originals) assert.equal(readFileSync(file, "utf8"), text);
    } finally {
      closeDocument(header);
    }
  });

  await runTest("manual checks reuse a compiler without retaining stale files, defines or includes", async () => {
    if (options.serverOnly) throw new SkipTest("program checks are provided by the Bridge");
    const dir = path.join(temporaryRoot, "check reuse");
    mkdirSync(dir);
    const file = path.join(dir, "stage.frag"), header = path.join(dir, "value.glsl");
    const variant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: { MODE: "1" } };
    const check = async (choice = variant) => {
      const { diagnostics } = await connection.request("shaderTools/checkProgram", { variant: choice, sources: [file] });
      return diagnostics.filter(d => d.severity === 1);
    };
    const clean = "#version 460 core\n#if MODE != 1\n#error wrong mode\n#endif\n" +
      '// included in the distribution\n/* example \\\n#include "comment.glsl"\n*/\nvoid main(){}\n';
    writeFileSync(file, clean);
    assert.deepEqual(await check(), []);
    const started = connection.serverPids.size;
    assert.deepEqual(await check(), []);
    // Closed files get no didChange. Two errors in succession exercise paired #line probes.
    for (const [prefix, symbol, line] of [["", "firstValue", 2], ["\n", "secondValue", 3]]) {
      writeFileSync(file, "#version 460 core\n#line 80 7\n" + prefix + "void main(){float v=" + symbol + ";}\n");
      const errors = await check();
      assert.ok(errors.some(d => d.line === line && d.message.includes(symbol)), JSON.stringify(errors));
    }
    writeFileSync(file, clean);
    assert.deepEqual(await check(), []);
    assert.equal(connection.serverPids.size, started, "an unchanged recipe launched another compiler");
    const wrong = await check({ ...variant, defines: { MODE: "2" } });
    assert.ok(wrong.some(d => d.message.includes("wrong mode")), JSON.stringify(wrong));
    assert.deepEqual(await check(), []);

    writeFileSync(file, '#version 460 core\n#extension GL_GOOGLE_include_directive: require\n#include "value.glsl"\nvoid main(){}\n');
    writeFileSync(header, "float value = 1.0;\n");
    assert.deepEqual(await check(), []);
    writeFileSync(header, "float value = changedOnDisk;\n");
    const changed = await check();
    assert.ok(changed.some(d => d.message.includes("changedOnDisk")), JSON.stringify(changed));
  });

  await runTest("a live program uses a newly included buffer and discards its unsaved edits on close", async () => {
    if (options.serverOnly) throw new SkipTest("live programs are provided by the Bridge");
    const dir = path.join(temporaryRoot, "program include edits");
    mkdirSync(dir);
    const file = path.join(dir, "stage.frag"), header = path.join(dir, "brightness.glsl");
    const value = "#define BRIGHTNESS 1.0\n";
    const local = "#version 460 core\n" + value + "void main(){float v=BRIGHTNESS;}\n";
    const included = local.replace(value, '#extension GL_GOOGLE_include_directive : require\n#include "brightness.glsl"\n');
    writeFileSync(file, local);
    writeFileSync(header, value);
    openDocument(file, "shader-tools-glsl", 1, local);
    openDocument(header, "shader-tools-glsl", 1, value);
    let headerOpen = true;
    const edit = (source, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: uriFor(source), version: 2 }, contentChanges: [{ text }],
    });
    const errors = async () => (await pullDiagnostics(file)).filter(d => d.severity === 1);
    try {
      activeVariant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {} };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant, sources: [file] });
      assert.deepEqual(await errors(), []);
      // Both edits arrive before the previous dependency tree can be rebuilt.
      edit(file, included);
      edit(header, value.replace("1.0", "unsavedBrightness"));
      const broken = await errors();
      assert.ok(broken.some(d => d.message.includes("unsavedBrightness")), JSON.stringify(broken));
      closeDocument(header);
      headerOpen = false;
      assert.deepEqual(await errors(), []);
      assert.equal(readFileSync(header, "utf8"), value);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      if (headerOpen) closeDocument(header);
      closeDocument(file);
    }
  });

  await runTest("a live program resolves a missing include when the file is created", async () => {
    if (options.serverOnly) throw new SkipTest("live programs are provided by the Bridge");
    const dir = path.join(temporaryRoot, "program missing include");
    mkdirSync(dir);
    const file = path.join(dir, "stage.frag"), header = path.join(dir, "created.glsl");
    const text = '#version 460 core\n#extension GL_GOOGLE_include_directive : require\n#include "created.glsl"\n' +
      "void main(){float v=BRIGHTNESS;}\n";
    writeFileSync(file, text);
    openDocument(file, "shader-tools-glsl", 1, text);
    const errors = async () => (await pullDiagnostics(file)).filter(d => d.severity === 1);
    try {
      activeVariant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {} };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant, sources: [file] });
      const missing = await errors();
      assert.ok(missing.some(d => d.message.includes("created.glsl")), JSON.stringify(missing));
      writeFileSync(header, "#define BRIGHTNESS 1.0\n");
      connection.notify("workspace/didChangeWatchedFiles", { changes: [{ uri: uriFor(header), type: 1 }] });
      assert.deepEqual(await errors(), []);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      closeDocument(file);
    }
  });

  await runTest("the latest program edit wins after a burst and undo", async () => {
    if (options.serverOnly) throw new SkipTest("program diagnostics are provided by the Bridge");
    const dir = path.join(temporaryRoot, "program typing");
    mkdirSync(dir);
    const file = path.join(dir, "typed.frag"), uri = uriFor(file);
    const variant = { url: uri, shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {} };
    const clean = "#version 460 core\n#line 40 1\nvoid main(){float x=1.0;}\n";
    writeFileSync(file, clean);
    openDocument(file, "shader-tools-glsl", 1, clean);
    let version = 1;
    const edit = text => connection.notify("textDocument/didChange", {
      textDocument: { uri, version: ++version }, contentChanges: [{ text }],
    });
    const errors = async () => (await pullDiagnostics(file)).filter(d => d.severity === 1);
    try {
      activeVariant = variant;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: variant, sources: [file] });
      assert.deepEqual(await errors(), []);
      edit(clean.replace("1.0", "previousError"));
      assert.ok((await errors()).some(d => d.message.includes("previousError")));
      const mark = connection.marker();
      for (let i = 0; i < 20; i++) edit(clean.replace("1.0", "typing" + i));
      edit(clean.replace("1.0", "finalError"));
      const last = await errors();
      assert.ok(last.some(d => d.range.start.line === 2 && d.message.includes("finalError")), JSON.stringify(last));
      await connection.waitForNotification("textDocument/publishDiagnostics",
        p => p.uri === uri && p.version === version && p.diagnostics.some(d => d.message.includes("finalError")), mark);
      edit(clean);
      assert.deepEqual(await errors(), []);
      await connection.waitForNotification("textDocument/publishDiagnostics",
        p => p.uri === uri && p.version === version && !p.diagnostics.some(d => d.severity === 1), mark);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      closeDocument(file);
    }
  });

  await runTest("editing either side of an expanded include moves live and one-shot source ranges", async () => {
    if (options.serverOnly) throw new SkipTest("source mapping is provided by the Bridge");
    const dir = path.join(temporaryRoot, "tracked slices");
    mkdirSync(dir);
    const stage = path.join(dir, "stage.frag"), header = path.join(dir, "color.glsl");
    const text = ["#version 460 core", "float base = 1.0;", '#include "color.glsl"', "void main(){", "  float n = shade(base);", "}"].join("\r\n");
    writeFileSync(stage, text);
    writeFileSync(header, "float shade(float x){return x;}");
    const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
    const sources = [{ file: stage, toLine: 2 }, header, { file: stage, fromLine: 4, toLine: 6 }];
    const edit = (version, contentChanges) => connection.notify("textDocument/didChange", {
      textDocument: { uri: variant.url, version }, contentChanges,
    });
    const errors = async () => (await pullDiagnostics(stage)).filter(d => d.severity === 1);
    openDocument(stage, "shader-tools-glsl", 1, text);
    try {
      activeVariant = variant;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: variant, sources });
      assert.deepEqual(await errors(), []);
      const start = { line: 2, character: 0 };
      edit(2, [{ range: { start, end: start }, text: "// ☀\r\n" }]);
      assert.deepEqual(await errors(), []);
      const edited = text.replace("#include", "// ☀\r\n#include").replace("float n", "// 🌊\r\n  float n").replace("shade(base)", "shade(missingValue)");
      edit(3, [{ text: edited }]);
      const line = positionAt(edited, "missingValue").line;
      const live = await errors();
      assert.ok(live.some(d => d.range.start.line === line && d.message.includes("missingValue")), JSON.stringify(live));
      const { diagnostics } = await connection.request("shaderTools/checkProgram", { variant, sources });
      assert.ok(diagnostics.some(d => d.file?.toLowerCase() === stage.toLowerCase() && d.line === line &&
        d.message.includes("missingValue")), JSON.stringify(diagnostics));
      edit(4, [{ text }]);
      assert.deepEqual(await errors(), []);
      assert.equal(readFileSync(stage, "utf8"), text);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      closeDocument(stage);
    }
  });

  await runTest("selecting a repeated GLSL source changes the definition context without editing the shared file", async () => {
    if (options.serverOnly) throw new SkipTest("program selection is provided by the Bridge");
    const dir = path.join(temporaryRoot, "repeated slices");
    mkdirSync(dir);
    const stage = path.join(dir, "stage.frag"), shared = path.join(dir, "body.glsl");
    const text = ["#version 460 core", "float first(float inputValue) { float value=1.0;", "}",
      "float second(float inputValue) { float value=2.0;", "}", "void main(){}"].join("\n");
    const body = "return /* 🌿 */ value + inputValue;";
    writeFileSync(stage, text);
    writeFileSync(shared, body);
    const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
    openDocument(stage, "shader-tools-glsl", 1, text);
    openDocument(shared, "shader-tools-glsl", 1, body);
    try {
      activeVariant = variant;
      for (const index of [1, 3, 1]) {
        const selected = { file: shared, preferred: true };
        const sources = [{ file: stage, toLine: 2 }, index === 1 ? selected : shared, { file: stage, fromLine: 3, toLine: 4 },
          index === 3 ? selected : shared, { file: stage, fromLine: 5 }];
        connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: variant, sources });
        assert.deepEqual((await pullDiagnostics(stage)).filter(d => d.severity === 1), []);
        for (const name of ["value", "inputValue"]) {
          const definition = await connection.request("textDocument/definition", {
            textDocument: { uri: uriFor(shared) }, position: positionAt(body, name, 1),
          });
          const [target] = [definition].flat();
          assert.ok(target, name + " missing in part " + index);
          assert.equal(fileURLToPath(target.targetUri ?? target.uri).toLowerCase(), stage.toLowerCase());
          assert.deepEqual((target.targetSelectionRange ?? target.range).start, { line: index, character: text.split("\n")[index].indexOf(name) });
        }
      }
      assert.equal(readFileSync(shared, "utf8"), body);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      closeDocument(shared);
      closeDocument(stage);
    }
  });

  await runTest("numeric #line source IDs map errors back to physical slices", async () => {
    if (options.serverOnly) throw new SkipTest("program checks are provided by the Bridge");
    const dir = path.join(temporaryRoot, "program lines");
    mkdirSync(dir);
    const stage = path.join(dir, "composed.frag");
    writeFileSync(stage, "// skipped\nvoid main(){\n float v = missingInput;\n}\n");
    const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
    const { diagnostics } = await connection.request("shaderTools/checkProgram", {
      variant, sources: [{ text: "#version 460 core\n#line 40 2" }, { file: stage, fromLine: 2 }],
    });
    assert.ok(diagnostics.some(d => d.file?.toLowerCase() === stage.toLowerCase() && d.line === 2 &&
      d.message.includes("missingInput")), JSON.stringify(diagnostics));
  });

  await runTest("macro #line, observable line values and conflicting source IDs keep safe diagnostic locations", async () => {
    if (options.serverOnly) throw new SkipTest("line mapping is provided by the Bridge");
    const dir = path.join(temporaryRoot, "logical lines");
    mkdirSync(dir);
    const file = path.join(dir, "main.frag"), header = path.join(dir, "header.glsl");
    const variant = { url: uriFor(file), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: {}, includes: [] };
    const sources = [file];
    const text = "#version 460 core\n#define DEST 444\n#line /* label */ DEST 9\nvoid main(){float v=missingValue;}";
    writeFileSync(file, text);
    writeFileSync(header, "#line 4 9\nfloat z=badHeader;\n");
    openDocument(file, "shader-tools-glsl", 1, text);
    const check = () => connection.request("shaderTools/checkProgram", { variant, sources });
    const edit = (version, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: variant.url, version }, contentChanges: [{ text }],
    });
    try {
      activeVariant = variant;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: variant, sources });
      const live = await pullDiagnostics(file);
      assert.ok(live.some(d => d.range.start.line === 3 && d.message.includes("missingValue")), JSON.stringify(live));
      edit(2, "#version 460 core\n#line 80 7\n#if __LINE__ != 80\n#error wrong_branch\n#endif\nvoid main(){float v=missingValue;}");
      const result = await check();
      assert.ok(result.diagnostics.some(d => d.line === 5 && d.message.includes("missingValue")), JSON.stringify(result));
      assert.ok(!result.diagnostics.some(d => d.message.includes("wrong_branch")));
      edit(3, '#version 460 core\n#extension GL_GOOGLE_include_directive: require\n#include "header.glsl"\nvoid main(){float v=missingValue;}');
      const conflict = await check();
      const issue = conflict.diagnostics.find(d => d.message.includes("badHeader"));
      assert.ok(issue && issue.file == null, JSON.stringify(conflict));
      assert.deepEqual(issue.candidates.map(c => [path.basename(c.file), c.line]), [["main.frag", 3], ["header.glsl", 1]]);
    } finally {
      activeVariant = null;
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      closeDocument(file);
    }
  });

  await runTest("program preamble does not shift diagnostics in an unsaved include", async () => {
    if (options.serverOnly) throw new SkipTest("program checks are provided by the Bridge");
    const dir = path.join(temporaryRoot, "program preamble");
    mkdirSync(dir);
    writeFileSync(path.join(dir, ".shadertools.json"), JSON.stringify({
      glsl: { targetClient: "None", spirvVersion: "None", preamble: "version.glsl" },
    }));
    writeFileSync(path.join(dir, "version.glsl"), "#version 460 core\n#extension GL_GOOGLE_include_directive : require\n");
    const header = path.join(dir, "value.glsl"), stage = path.join(dir, "example.frag");
    writeFileSync(header, "const float x = 1.0;\n");
    writeFileSync(stage, '#include "value.glsl"\nvoid main(){float v=x;}\n');
    openDocument(header, "shader-tools-glsl", 1, "// 🌊\nconst float x = missingValue;\n");
    try {
      const variant = { url: uriFor(stage), shadingLanguage: "Glsl", entryPoint: "main", defines: {}, includes: [] };
      const { diagnostics } = await connection.request("shaderTools/checkProgram", { variant, sources: [stage] });
      assert.ok(diagnostics.some(d => d.file?.toLowerCase() === header.toLowerCase() && d.line === 1 &&
        d.message.includes("missingValue")), JSON.stringify(diagnostics));
    } finally {
      closeDocument(header);
    }
  });

  await runTest("a newly opened project sees existing unsaved transitive includes", async () => {
    if (options.serverOnly) throw new SkipTest("project context routing is provided by the Bridge");
    const project = path.join(temporaryRoot, "opened last");
    const shared = path.join(temporaryRoot, "edited first");
    mkdirSync(project);
    mkdirSync(shared);
    writeFileSync(path.join(project, ".shadertools.json"), JSON.stringify({ includes: [shared] }));
    writeFileSync(path.join(shared, ".shadertools.json"), JSON.stringify({ validate: false }));
    const leaf = path.join(shared, "leaf.glsl");
    const header = path.join(shared, "first.glsl");
    const source = path.join(project, "main.frag");
    const opened = [];
    try {
      for (const [file, disk, buffer] of [
        [leaf, "float diskLeaf() { return 1.0; }\n", "float editedLeaf() { return 1.0; }\n"],
        [header, "// no includes on disk\n", '#include "leaf.glsl"\n'],
      ]) {
        writeFileSync(file, disk);
        openDocument(file, "shader-tools-glsl", 1, disk);
        opened.push(file);
        connection.notify("textDocument/didChange", { textDocument: { uri: uriFor(file), version: 2 }, contentChanges: [{ text: buffer }] });
      }
      const text = '#version 450\n#extension GL_GOOGLE_include_directive : require\n#include "first.glsl"\nvoid main() { float value = editedLeaf(); }\n';
      writeFileSync(source, text);
      openDocument(source, "shader-tools-glsl", 1, text);
      opened.push(source);
      const diagnostics = await pullDiagnostics(source);
      assert.ok(!diagnostics.some(item => item.severity === 1), JSON.stringify(diagnostics));
      const definition = await connection.request("textDocument/definition", {
        textDocument: { uri: uriFor(source) }, position: positionAt(text, "editedLeaf", 2),
      });
      assert.ok(locationUris(definition).some(target => fileURLToPath(target).toLowerCase() === leaf.toLowerCase()), JSON.stringify(definition));
    } finally {
      for (const file of opened.reverse()) closeDocument(file);
    }
  });

  await runTest("closed selected variant roots retain and reload nested configuration", async () => {
    if (options.serverOnly) throw new SkipTest("configuration discovery is provided by the Bridge");
    const directory = path.join(temporaryRoot, "nested variant");
    const includes = path.join(directory, "include");
    mkdirSync(includes, { recursive: true });
    const config = path.join(directory, ".shadertools.json");
    const source = path.join(directory, "main.frag");
    const header = path.join(includes, "variant-shared.glsl");
    const headerConfig = path.join(includes, ".shadertools.json");
    writeFileSync(headerConfig, JSON.stringify({ defines: { ROOT_TINT: "0.25", HEADER_ONLY: "1" }, validate: false }));
    writeFileSync(header, "vec4 variantColor() { return vec4(ROOT_TINT); }\n");
    const text = '#version 450\n#extension GL_GOOGLE_include_directive : require\n#if USE_HEADER\n#include "variant-shared.glsl"\n#endif\nlayout(location = 0) out vec4 color;\nvoid main() {\n#if USE_HEADER\n color = variantColor();\n#else\n color = vec4(ROOT_TINT);\n#endif\n}\n';
    writeFileSync(source, text);
    const settings = { includes: ["include"], defines: { ROOT_TINT: "1.0", USE_HEADER: "1" } };
    writeFileSync(config, JSON.stringify(settings));
    const contextFor = () => connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(source) } });
    let sourceOpen = false;
    let headerOpen = false;
    try {
      activeVariant = { url: uriFor(source), shadingLanguage: "Glsl", entryPoint: "main", stage: "fragment", defines: { SELECTED: "1" }, includes: [] };
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant });
      assert.equal((await contextFor()).configurationPath.toLowerCase(), config.toLowerCase(), "unopened variant root missed nested config");
      openDocument(source, "shader-tools-glsl", 1, text);
      sourceOpen = true;
      openDocument(header, "shader-tools-glsl", 1, readFileSync(header, "utf8"));
      headerOpen = true;
      closeDocument(source);
      sourceOpen = false;
      const closed = await contextFor();
      assert.equal(closed.configurationPath.toLowerCase(), config.toLowerCase());
      assert.equal(closed.defines.ROOT_TINT, "1.0");
      settings.defines.ROOT_TINT = "0.5";
      writeFileSync(config, JSON.stringify(settings));
      connection.notify("workspace/didChangeConfiguration", { settings: {} });
      const reloaded = await contextFor();
      assert.equal(reloaded.configurationPath.toLowerCase(), config.toLowerCase());
      assert.equal(reloaded.defines.ROOT_TINT, "0.5");
      assert.equal(reloaded.defines.SELECTED, "1");
      assert.ok(!((await pullDiagnostics(header)).some(item => item.severity === 1)), "open header lost variant root settings");
      settings.defines.USE_HEADER = "0";
      writeFileSync(config, JSON.stringify(settings));
      connection.notify("workspace/didChangeConfiguration", { settings: {} });
      assert.equal((await contextFor()).defines.USE_HEADER, "0");
      const headerContext = () => connection.request("shaderTools/compilationContext", { textDocument: { uri: uriFor(header) } });
      const detached = await headerContext();
      assert.equal(detached.configurationPath.toLowerCase(), headerConfig.toLowerCase(), "detached header retained variant root config");
      assert.equal(detached.defines.ROOT_TINT, "0.25");
      assert.equal(detached.defines.HEADER_ONLY, "1");
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      assert.equal((await headerContext()).configurationPath.toLowerCase(), headerConfig.toLowerCase());
    } finally {
      connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
      activeVariant = null;
      if (sourceOpen) closeDocument(source);
      if (headerOpen) closeDocument(header);
    }
  });

  await runTest("folding ranges cover nested GLSL scopes", async () => {
    const ranges = await connection.request("textDocument/foldingRange", {
      textDocument: { uri: uriFor(featurePath) },
    });
    assert.ok(Array.isArray(ranges) && ranges.length >= 3, `expected at least 3 folding ranges, received ${ranges?.length ?? 0}`);
    assert.ok(ranges.some((range) => range.startLine < range.endLine), "folding ranges did not span multiple lines");
  });

  await runTest("WGSL formatting leaves the document and selection untouched", async () => {
    if (options.serverOnly) throw new SkipTest("local formatting runs in the Bridge");
    const file = path.join(shaderDirectory, "compute.wgsl");
    const text = "@compute @workgroup_size(1) fn main(){let x=1u;}\n";
    writeFileSync(file, text);
    openDocument(file, "shader-tools-wgsl", 1, text);
    try {
      const request = { textDocument: { uri: uriFor(file) }, options: { insertSpaces: true, tabSize: 4 } };
      assert.deepEqual(await connection.request("textDocument/formatting", request), []);
      assert.deepEqual(await connection.request("textDocument/rangeFormatting", {
        ...request, range: { start: { line: 0, character: 0 }, end: { line: 1, character: 0 } },
      }), []);
    } finally {
      closeDocument(file);
    }
  });

  await runTest("formatting uses clang-format when available", async () => {
    if (!clangFormatDirectory) {
      throw new SkipTest("clang-format was not found in PATH or a known Visual Studio LLVM directory");
    }
    assert.equal(initializeCapabilities.documentFormattingProvider, true, "server did not advertise formatting with clang-format available");
    writeFileSync(path.join(shaderDirectory, ".clang-format"), "BasedOnStyle: LLVM\nIndentWidth: 2\nAllowShortFunctionsOnASingleLine: None\n");
    const formattingPath = path.join(shaderDirectory, "format me.frag.glsl");
    const formattingText = "#version 450\nvoid main(){vec4 value=vec4(1.0);}\n";
    writeFileSync(formattingPath, formattingText);
    openDocument(formattingPath, "shader-tools-glsl", 1, formattingText);
    const edits = await connection.request("textDocument/formatting", {
      textDocument: { uri: uriFor(formattingPath) },
      options: { tabSize: 4, insertSpaces: true },
    });
    assert.ok(Array.isArray(edits) && edits.length > 0, "formatting returned no edits");
    if (options.serverOnly) {
      assert.match(edits[0].newText, /void main\(\) \{/);
      closeDocument(formattingPath);
      return;
    }
    const applyEdit = (source, { range, newText }) => {
      const lines = source.split("\n");
      const offset = ({ line, character }) => {
        assert.ok(line < lines.length && character <= lines[line].replace(/\r$/, "").length);
        return lines.slice(0, line).reduce((total, value) => total + value.length + 1, 0) + character;
      };
      return source.slice(0, offset(range.start)) + newText + source.slice(offset(range.end));
    };
    assert.equal(edits.length, 1);
    const formatted = applyEdit(formattingText, edits[0]);
    assert.match(formatted, /void main\(\) \{/);
    assert.ok(formatted.startsWith("#version 450\n"));
    const prefix = "// 😀 untouched\r\n".repeat(120);
    const pasted = prefix + "void main() {\r\n  float x=1.;\r\n  x += 2.;\r\n}\r\n";
    const rangeRequest = () => connection.request("textDocument/rangeFormatting", {
      textDocument: { uri: uriFor(formattingPath) },
      range: { start: { line: 121, character: 2 }, end: { line: 121, character: 13 } },
      options: { tabSize: 4, insertSpaces: true },
    });
    const replaceBuffer = (version, text) => connection.notify("textDocument/didChange", {
      textDocument: { uri: uriFor(formattingPath), version }, contentChanges: [{ text }],
    });
    await replaceBuffer(2, pasted);
    const rangeEdits = await rangeRequest();
    assert.equal(rangeEdits.length, 1);
    assert.equal(rangeEdits[0].range.start.line, 121, JSON.stringify(rangeEdits[0].range));
    assert.equal(rangeEdits[0].range.end.line, 121);
    const afterPaste = applyEdit(pasted, rangeEdits[0]);
    assert.ok(afterPaste.startsWith(prefix + "void main() {\r\n"));
    assert.match(afterPaste, /float x = 1\.;\r\n  x \+= 2\.;\r\n\}\r\n$/);
    await replaceBuffer(3, afterPaste);
    assert.deepEqual(await rangeRequest(), [], "formatting an unchanged range should not edit the buffer");
    const headers = '#include "paint.glsl"\n#include "display.glsl"\n';
    const protectedBlock = "//clang-format off\nfloat     x=1.;\n//clang-format on\n";
    const source = headers + protectedBlock + "void main(){float y=2.;}\n";
    await replaceBuffer(4, source);
    const safeEdits = await connection.request("textDocument/formatting", {
      textDocument: { uri: uriFor(formattingPath) },
      options: { tabSize: 4, insertSpaces: true },
    });
    assert.equal(safeEdits.length, 1);
    const safe = applyEdit(source, safeEdits[0]);
    assert.ok(safe.startsWith(headers + protectedBlock), "formatter changed include order or disabled lines");
    assert.match(safe, /float y = 2\.;/);
    // VS includes the newline preceding a pasted statement. Passing that newline
    // to clang-format can extend the edit to the end of the enclosing block.
    const before = "void main() {\r\n    float x=1.;";
    const statement = "    vec3 checkColor=vec3( 0.1, 0.2, 0.3 ); // цвет 🎨";
    const tail = "\r\n    float y=x+1.;\r\n    if (y>0.) x=y;\r\n}\r\n";
    for (const [index, eol] of ["\n", "\r\n"].entries()) {
      const input = before + eol + statement + tail;
      await replaceBuffer(5 + index, input);
      const pasteEdits = await connection.request("textDocument/rangeFormatting", {
        textDocument: { uri: uriFor(formattingPath) },
        range: { start: { line: 1, character: before.split("\n")[1].length }, end: { line: 2, character: statement.length } },
        options: { tabSize: 4, insertSpaces: true },
      });
      assert.equal(pasteEdits.length, 1);
      const result = applyEdit(input, pasteEdits[0]);
      assert.ok(result.startsWith(before), result);
      assert.ok(result.endsWith(tail), result);
      assert.match(result, /vec3 checkColor = vec3\(0\.1, 0\.2, 0\.3\); .*цвет 🎨/);
    }
    closeDocument(formattingPath);
  });

  await runTest("shader variant switches inactive-region diagnostics", async () => {
    const variantPath = path.join(shaderDirectory, "variant switch.frag.glsl");
    const variantText = `#version 450
#ifdef FEATURE_ON
const float activeValue = 1.0;
#else
const float fallbackValue = 0.0;
#endif
layout(location = 0) out vec4 outColor;
void main() {
    outColor = vec4(fallbackValue);
}
`;
    writeFileSync(variantPath, variantText);
    openDocument(variantPath, "shader-tools-glsl", 1, variantText);
    const before = await pullDiagnostics(variantPath);
    const inactiveBefore = before.filter((item) => item.tags?.includes(1));
    assert.ok(inactiveBefore.length > 0, "default variant produced no inactive-region diagnostic");
    assert.ok(inactiveBefore.some((item) => item.range.start.line <= 2 && item.range.end.line >= 2), "FEATURE_ON branch was not inactive by default");

    activeVariant = {
      url: uriFor(variantPath),
      shadingLanguage: "Glsl",
      entryPoint: "main",
      stage: "fragment",
      defines: { FEATURE_ON: "1" },
      includes: [],
    };
    connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: activeVariant });
    const after = await pullDiagnostics(variantPath);
    const inactiveAfter = after.filter((item) => item.tags?.includes(1));
    assert.ok(inactiveAfter.length > 0, "selected variant produced no inactive-region diagnostic");
    assert.ok(inactiveAfter.some((item) => item.range.start.line <= 4 && item.range.end.line >= 4), "fallback branch did not become inactive");
    assert.ok(!inactiveAfter.some((item) => item.range.start.line <= 2 && item.range.end.line >= 2), "FEATURE_ON branch remained inactive after selecting its variant");
    connection.notify("textDocument/didChangeShaderVariant", { shaderVariant: null });
    activeVariant = null;
    closeDocument(variantPath);
  });

  await runTest("HLSL diagnostics and completion use the bundled DXC", async () => {
    const uri = uriFor(hlslPath);
    let marker = connection.marker();
    openDocument(hlslPath, "shader-tools-hlsl", 1, hlslInvalidText);
    const invalid = await connection.waitForNotification(
      "textDocument/publishDiagnostics",
      (params) => params.uri === uri && params.diagnostics.some((item) => item.severity === 1),
      marker,
      DIAGNOSTIC_TIMEOUT_MS,
    );
    assert.ok(invalid.diagnostics.some((item) => /expected|error|syntax|;/i.test(item.message)), "DXC diagnostic did not describe the invalid shader");

    marker = connection.marker();
    connection.notify("textDocument/didChange", {
      textDocument: { uri, version: 2 },
      contentChanges: [{ text: hlslValidText }],
    });
    await connection.waitForNotification(
      "textDocument/publishDiagnostics",
      (params) => params.uri === uri && !params.diagnostics.some((item) => item.severity === 1),
      marker,
      DIAGNOSTIC_TIMEOUT_MS,
    );

    const completion = await connection.request("textDocument/completion", {
      textDocument: { uri },
      position: positionAt(hlslValidText, "return localShade", "return ".length),
      context: { triggerKind: 1 },
    });
    const labels = new Set(completionItems(completion).map((item) => item.label));
    assert.ok(labels.has("localShade"), `localShade missing from ${labels.size} HLSL completion items`);
    assert.ok(labels.has("saturate"), `saturate intrinsic missing from ${labels.size} HLSL completion items`);
    closeDocument(hlslPath);
  });

  await runTest("manual validation returns current GLSL and HLSL diagnostics", async () => {
    const glsl = await connection.request("textDocument/diagnostic", { textDocument: { uri: uriFor(featurePath) } });
    assert.equal(glsl?.kind, "full");
    assert.ok(Array.isArray(glsl.items));
    assert.equal(glsl.items.some(item => item.severity === 1), false);
    openDocument(hlslPath, "shader-tools-hlsl", 3, hlslValidText);
    const hlsl = await connection.request("textDocument/diagnostic", { textDocument: { uri: uriFor(hlslPath) } });
    assert.equal(hlsl?.kind, "full");
    assert.ok(Array.isArray(hlsl.items));
    assert.equal(hlsl.items.some(item => item.severity === 1), false);
    const definition = await connection.request("textDocument/definition", {
      textDocument: { uri: uriFor(hlslPath) },
      position: positionAt(hlslValidText, "shared ü.hlsli", 8),
    });
    assert.ok(locationUris(definition).some((target) =>
      decodeURIComponent(target).toLowerCase() === decodeURIComponent(uriFor(sharedHlslPath)).toLowerCase()),
      "the HLSL include filename did not resolve to its configured header");
    closeDocument(hlslPath);
  });

  await runTest("shutdown leaves no bridge-owned server process", async () => {
    closeDocument(featurePath);
    const result = await connection.request("shutdown", null);
    assert.equal(result, null);
    shutdownSent = true;
    connection.notify("exit", null);
    connection.child.stdin.end();
    let exit;
    try {
      exit = await connection.waitForExit();
    } catch (error) {
      if (options.serverOnly) {
        connection.terminate();
        await connection.waitForExit();
        console.log("INFO direct server required termination after protocol shutdown");
        return;
      }
      throw error;
    }
    assert.equal(exit.code, 0, `host exited with code ${exit.code}, signal ${exit.signal}`);
    if (!options.serverOnly) {
      await assertProjectServersExited(connection);
    }
  });

  await runTest("restart accepts a VS UTF-8 preamble and a workspace with a trailing separator", async () => {
    if (options.serverOnly) throw new SkipTest("this tests VS-to-Bridge startup");
    const workspace = temporaryRoot + path.sep;
    const restarted = new LspConnection(options.bridge, ["--server", options.server, "--workspace", workspace], {
      cwd: temporaryRoot, env: environment,
    });
    try {
      // Visual Studio's StreamWriter can send its UTF-8 preamble before the first LSP header.
      restarted.child.stdin.write(Buffer.from([0xef, 0xbb, 0xbf]));
      const rootUri = uriFor(workspace);
      const result = await restarted.request("initialize", {
        processId: process.pid, rootPath: workspace, rootUri,
        workspaceFolders: [{ uri: rootUri, name: "Reopened shader workspace" }], capabilities: {},
      });
      assert.ok(result.capabilities.documentSymbolProvider);
      restarted.notify("initialized", {});
      restarted.notify("textDocument/didOpen", {
        textDocument: { uri: uriFor(featurePath), languageId: "shader-tools-glsl", version: 1, text: featureText },
      });
      const symbols = await restarted.request("textDocument/documentSymbol", { textDocument: { uri: uriFor(featurePath) } });
      assert.ok(symbols.some(item => item.name === "computeLocal"));
      assert.equal(await restarted.request("shutdown", null), null);
      restarted.notify("exit", null);
      restarted.child.stdin.end();
      assert.equal((await restarted.waitForExit()).code, 0);
      await assertProjectServersExited(restarted);
    } finally {
      if (!restarted.exitResult) {
        restarted.terminate();
        await restarted.waitForExit();
      }
    }
  });

  await runTest("forced bridge termination kills project servers and active clang-format descendant", async () => {
    if (options.serverOnly) throw new SkipTest("job containment belongs to the bridge");
    if (process.platform !== "win32") throw new SkipTest("Windows Job Objects are only available on Windows");

    const formatterDirectory = path.join(temporaryRoot, "blocking formatter");
    const formatterExecutable = await compileBlockingClangFormat(formatterDirectory);
    const formatterMarker = path.join(temporaryRoot, "active formatter.pid");
    assert.equal(path.basename(formatterExecutable).toLowerCase(), "clang-format.exe");

    const environment = {
      ...process.env,
      SHADER_TOOLS_FORMATTER_MARKER: formatterMarker,
    };
    const forced = new LspConnection(
      options.bridge,
      [
        "--server",
        options.server,
        "--workspace",
        temporaryRoot,
        "--format-directory",
        formatterDirectory,
      ],
      { cwd: temporaryRoot, env: environment },
    );

    try {
      const rootUri = uriFor(temporaryRoot);
      const initialize = await forced.request("initialize", {
        processId: process.pid,
        clientInfo: { name: "shader-tools-lifecycle-smoke", version: "1" },
        rootPath: temporaryRoot,
        rootUri,
        workspaceFolders: [{ uri: rootUri, name: path.basename(temporaryRoot) }],
        capabilities: {
          general: { positionEncodings: ["utf-16"] },
          workspace: { configuration: true, workspaceFolders: true },
        },
      });
      assert.equal(initialize?.capabilities?.documentFormattingProvider, true, "blocking clang-format was not detected");
      forced.notify("initialized", {});

      const formattingPath = path.join(shaderDirectory, "force kill formatting.frag.glsl");
      const formattingText = "#version 450\nvoid main(){vec4 value=vec4(1.0);}\n";
      writeFileSync(formattingPath, formattingText);
      forced.notify("textDocument/didOpen", {
        textDocument: {
          uri: uriFor(formattingPath),
          languageId: "shader-tools-glsl",
          version: 1,
          text: formattingText,
        },
      });
      const secondProject = path.join(temporaryRoot, "force kill second project");
      mkdirSync(secondProject);
      writeFileSync(path.join(secondProject, ".shadertools.json"), JSON.stringify({ defines: { SECOND_PROJECT: "1" } }));
      const secondFile = path.join(secondProject, "other.frag");
      writeFileSync(secondFile, formattingText);
      const secondUri = uriFor(secondFile);
      forced.notify("textDocument/didOpen", { textDocument: { uri: secondUri, languageId: "shader-tools-glsl", version: 1, text: formattingText } });
      const symbols = await forced.request("textDocument/documentSymbol", { textDocument: { uri: secondUri } });
      assert.ok(symbols.some(symbol => symbol.name === "main"));
      const formattingRequest = forced.request("textDocument/formatting", {
        textDocument: { uri: uriFor(formattingPath) },
        options: { tabSize: 4, insertSpaces: true },
      }).catch(() => undefined);

      const formatterPid = await waitForPidMarker(formatterMarker, DIAGNOSTIC_TIMEOUT_MS);
      assert.ok(forced.serverPids.size >= 2, `expected PIDs for both project servers:\n${forced.stderr}`);
      assert.ok(!forced.serverPids.has(formatterPid), "formatter PID unexpectedly equals a server PID");
      for (const pid of forced.serverPids) assert.equal(isProcessAlive(pid), true, `project PID ${pid} already exited`);
      assert.equal(isProcessAlive(formatterPid), true, "blocking formatter exited before forced bridge termination");

      const serverExits = [...forced.serverPids].map(pid => waitForPidExit(pid, 5_000));
      const formatterExit = waitForPidExit(formatterPid, 5_000);
      assert.equal(forced.child.kill(), true, `could not terminate owned bridge PID ${forced.child.pid}`);
      await forced.waitForExit(5_000);
      await Promise.all([...serverExits, formatterExit, formattingRequest]);
      for (const pid of forced.serverPids) assert.equal(isProcessAlive(pid), false, `server PID ${pid} survived forced bridge termination`);
      assert.equal(isProcessAlive(formatterPid), false, `clang-format PID ${formatterPid} survived forced bridge termination`);
    } finally {
      if (!forced.exitResult) {
        forced.terminate();
        try {
          await forced.waitForExit(3_000);
        } catch {
          // The bridge was force-terminated; its job owns descendant cleanup.
        }
      }
    }
  });
}

try {
  await main();
} catch (error) {
  failed += 1;
  failures.push({ name: "harness", error });
  console.error(`FAIL harness: ${error.stack ?? error}`);
} finally {
  if (connection && !connection.exitResult) {
    try {
      if (initialized && !shutdownSent) {
        await connection.request("shutdown", null, 2_000);
        connection.notify("exit", null);
        connection.child.stdin.end();
        await connection.waitForExit(3_000);
      }
    } catch {
      connection.terminate();
      try {
        await connection.waitForExit(2_000);
      } catch {
        // The process was already force-terminated; there is nothing else owned by this harness.
      }
    }
  }

  const resolvedTemporaryRoot = path.resolve(temporaryRoot);
  const resolvedTempDirectory = path.resolve(os.tmpdir());
  if (
    resolvedTemporaryRoot.startsWith(`${resolvedTempDirectory}${path.sep}`) &&
    path.basename(resolvedTemporaryRoot).startsWith("Shader Tools Ω workspace ")
  ) {
    rmSync(resolvedTemporaryRoot, { recursive: true, force: true });
  } else {
    failures.push({ name: "cleanup", error: new Error(`Refused to remove unexpected path ${resolvedTemporaryRoot}`) });
    failed += 1;
  }
}

console.log(`TOTAL ${passed + failed + skipped} PASS ${passed} FAIL ${failed} SKIP ${skipped}`);
if (failures.length > 0) {
  for (const failure of failures) console.error(`  ${failure.name}: ${failure.error.stack ?? failure.error}`);
  process.exitCode = 1;
}
