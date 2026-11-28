// Roslyn helper orchestration, following the Go/Rust adapter precedent: the
// helper is owned by Archify, pinned by a lock file, compiled on first use in
// an archify-owned cache directory keyed by its source digest, and never
// receives the analyzed repository path — only captured bytes over stdin.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';
import { fail } from '../shared/diagnostics.mjs';

const HELPER_DIR = fileURLToPath(new URL('./roslyn-helper/', import.meta.url));
const HELPER_SOURCES = ['Archify.RoslynHelper.csproj', 'Program.cs', 'Model.cs', 'Extractor.cs', 'FunctionMeasurement.cs', 'packages.lock.json'];
const ASSEMBLY_NAME = 'archify-roslyn-helper.dll';

export function helperDigest() {
  const hash = createHash('sha256');
  for (const name of HELPER_SOURCES) {
    hash.update(name);
    const file = path.join(HELPER_DIR, name);
    hash.update(fs.existsSync(file) ? fs.readFileSync(file) : Buffer.from('missing'));
  }
  return hash.digest('hex');
}

function command(executable, args, options, failure) {
  const result = spawnSync(executable, args, { encoding: 'utf8', timeout: 240000, maxBuffer: 256 * 1024 * 1024, ...options });
  if (result.error || result.status !== 0) {
    fail(result.error?.code === 'ENOENT' ? 'extract/csharp-unavailable' : failure.code, failure.message, {
      subject: { command: executable },
      evidence: { exit: result.status, code: result.error?.code ?? null, stderr: result.stderr?.trim().split('\n').slice(-8) },
      supportedFixes: failure.fixes,
    });
  }
  return result;
}

export function dotnetExecutable() {
  return process.env.ARCHIFY_DOTNET || 'dotnet';
}

function requireDotnet(dotnet) {
  command(dotnet, ['--version'], {}, {
    code: 'extract/csharp-unavailable',
    message: 'C# source analysis requires an installed .NET SDK (8 or newer) on PATH or in ARCHIFY_DOTNET.',
    fixes: ['install the .NET SDK and put dotnet on PATH', 'set ARCHIFY_DOTNET to an installed dotnet executable'],
  });
}

function cachePaths(digest) {
  const cache = path.join(os.tmpdir(), `archify-csharp-helper-v2-${digest}`);
  const assembly = path.join(cache, 'bin', ASSEMBLY_NAME);
  return { cache, marker: path.join(cache, 'build-ok.json'), assembly };
}

function cachedAssembly(paths, digest) {
  if (!fs.existsSync(paths.marker) || !fs.existsSync(paths.assembly)) return null;
  try {
    const record = JSON.parse(fs.readFileSync(paths.marker, 'utf8'));
    return record.digest === digest ? paths.assembly : null;
  } catch {
    return null;
  }
}

function copyHelperSources(sourceDir) {
  fs.mkdirSync(sourceDir, { recursive: true });
  for (const name of HELPER_SOURCES) {
    const from = path.join(HELPER_DIR, name);
    if (fs.existsSync(from)) fs.copyFileSync(from, path.join(sourceDir, name));
  }
}

function validateBuildOutput(buildBin, dotnet) {
  if (fs.existsSync(path.join(buildBin, ASSEMBLY_NAME))) return;
  fail('extract/csharp-helper-build-failed', 'The Roslyn helper build finished without producing its assembly.', {
    subject: { command: dotnet }, supportedFixes: ['report this analyzer failure'],
  });
}

function installBuild(buildBin, paths, digest, dotnet) {
  const targetBin = path.join(paths.cache, 'bin');
  fs.mkdirSync(paths.cache, { recursive: true });
  try {
    fs.renameSync(buildBin, targetBin);
  } catch (error) {
    if (!fs.existsSync(paths.assembly)) {
      fail('extract/csharp-helper-build-failed', 'The Roslyn helper build could not be installed in its cache.', {
        subject: { command: dotnet }, evidence: { code: error.code ?? null }, supportedFixes: ['remove the temporary archify-csharp-helper cache and retry'],
      });
    }
  }
  fs.writeFileSync(paths.marker, JSON.stringify({ digest, built: new Date().toISOString() }));
}

function buildHelper(dotnet, paths, digest) {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), 'archify-csharp-helper-build-'));
  try {
    const sourceDir = path.join(work, 'src');
    const buildBin = path.join(work, 'bin');
    copyHelperSources(sourceDir);
    command(dotnet, ['build', sourceDir, '--output', buildBin, '--nologo', '-p:RestoreLockedMode=true'], { cwd: sourceDir }, {
      code: 'extract/csharp-helper-build-failed',
      message: 'The Archify Roslyn helper could not be compiled with the installed .NET SDK. Its locked dependencies may need one network restore on first use.',
      fixes: ['check the SDK error above', 'allow one NuGet restore of the pinned helper dependencies', 'set ARCHIFY_DOTNET to a .NET 8+ SDK'],
    });
    validateBuildOutput(buildBin, dotnet);
    installBuild(buildBin, paths, digest, dotnet);
  } finally {
    fs.rmSync(work, { recursive: true, force: true });
  }
}

// Locate or build the helper, returning the path of the compiled assembly.
// The build copies the pinned sources into a temporary directory and installs
// its output with a directory rename, so parallel first-use analyses either
// reuse the completed output or replace it with identical bytes.
export function ensureHelper() {
  const dotnet = dotnetExecutable();
  requireDotnet(dotnet);
  const digest = helperDigest();
  const paths = cachePaths(digest);
  const cached = cachedAssembly(paths, digest);
  if (cached) return { assembly: cached, dotnet, cache: paths.cache, reused: true };
  buildHelper(dotnet, paths, digest);
  return { assembly: paths.assembly, dotnet, cache: paths.cache, reused: false };
}

export function runHelper(assembly, dotnet, input) {
  const result = spawnSync(dotnet, [assembly], {
    input: JSON.stringify(input), encoding: 'utf8', timeout: 240000, maxBuffer: 512 * 1024 * 1024,
  });
  if (result.error || result.status !== 0) {
    fail(result.error?.code === 'ENOENT' ? 'extract/csharp-unavailable' : 'extract/csharp-failed', 'The Roslyn helper could not complete source analysis.', {
      subject: { command: dotnet },
      evidence: { exit: result.status, code: result.error?.code ?? null, stderr: result.stderr?.trim().split('\n').slice(-8) },
      supportedFixes: ['install a .NET 8+ SDK and put dotnet on PATH, or set ARCHIFY_DOTNET', 'report persistent failures with the evidence'],
    });
  }
  try {
    return JSON.parse(result.stdout);
  } catch {
    fail('extract/csharp-output-invalid', 'The Roslyn helper returned invalid JSON.', { supportedFixes: ['report this analyzer failure'] });
  }
  return null;
}
