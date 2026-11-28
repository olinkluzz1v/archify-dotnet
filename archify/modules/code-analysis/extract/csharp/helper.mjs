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

// Locate or build the helper, returning the path of the compiled assembly.
// The build copies the pinned sources into the cache so the repository
// checkout is never dirtied and parallel analyses share one output.
export function ensureHelper() {
  const dotnet = dotnetExecutable();
  command(dotnet, ['--version'], {}, {
    code: 'extract/csharp-unavailable',
    message: 'C# source analysis requires an installed .NET SDK (8 or newer) on PATH or in ARCHIFY_DOTNET.',
    fixes: ['install the .NET SDK and put dotnet on PATH', 'set ARCHIFY_DOTNET to an installed dotnet executable'],
  });
  const digest = helperDigest();
  const cache = path.join(os.tmpdir(), `archify-csharp-helper-${digest.slice(0, 16)}`);
  const marker = path.join(cache, 'build-ok.json');
  const assembly = path.join(cache, 'bin', 'archify-roslyn-helper.dll');
  if (fs.existsSync(marker) && fs.existsSync(assembly)) {
    try {
      const record = JSON.parse(fs.readFileSync(marker, 'utf8'));
      if (record.digest === digest) return { assembly, dotnet, cache, reused: true };
    } catch { /* rebuild below */ }
  }

  const sourceDir = path.join(cache, 'src');
  fs.rmSync(sourceDir, { recursive: true, force: true });
  fs.mkdirSync(sourceDir, { recursive: true });
  for (const name of HELPER_SOURCES) {
    const from = path.join(HELPER_DIR, name);
    if (fs.existsSync(from)) fs.copyFileSync(from, path.join(sourceDir, name));
  }
  fs.rmSync(path.join(cache, 'bin'), { recursive: true, force: true });
  command(dotnet, ['build', sourceDir, '--output', path.join(cache, 'bin'), '--nologo', '-p:RestoreLockedMode=true'], { cwd: sourceDir }, {
    code: 'extract/csharp-helper-build-failed',
    message: 'The Archify Roslyn helper could not be compiled with the installed .NET SDK. Its locked dependencies may need one network restore on first use.',
    fixes: ['check the SDK error above', 'allow one NuGet restore of the pinned helper dependencies', 'set ARCHIFY_DOTNET to a .NET 8+ SDK'],
  });
  if (!fs.existsSync(assembly)) fail('extract/csharp-helper-build-failed', 'The Roslyn helper build finished without producing its assembly.', {
    subject: { command: dotnet }, supportedFixes: ['report this analyzer failure'],
  });
  fs.writeFileSync(marker, JSON.stringify({ digest, built: new Date().toISOString() }));
  return { assembly, dotnet, cache, reused: false };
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
