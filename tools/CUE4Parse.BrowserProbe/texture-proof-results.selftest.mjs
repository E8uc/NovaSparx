import assert from 'node:assert/strict';
import { createTextureProofRunner } from './texture-proof-results.mjs';

const missingKey = new Error('System.IO.InvalidDataException: No public AES key matched target GUID 11300E965C7BB8F8928C1086F06AEA5C.\n   at LiveTextureProbe.RunAsync()');

for (const variant of ['release', 'master']) {
  const result = {};
  const runner = createTextureProofRunner(result, () => {});
  const visited = [];
  await runner.run('liveTexture', async () => { throw missingKey; });
  await runner.run('relayTexture', async () => { throw missingKey; });
  await runner.run('genericTexture', async () => { visited.push(variant); });
  runner.assertPassed();
  assert.deepEqual(visited, [variant], 'Each parser variant must reach generic proof');
  assert.equal(result.textureProofStages.liveTexture.state, 'external/unavailable');
  assert.equal(result.textureProofStages.liveTexture.code, 'PUBLIC_AES_KEY_UNAVAILABLE');
  assert.equal(result.textureProofStages.liveTexture.keyGuid, '11300E965C7BB8F8928C1086F06AEA5C');
  assert.equal(result.textureProofStages.genericTexture.state, 'passed');
}

for (const message of [
  'Live BuildPatch pixels must match the desktop and captured browser reference',
  'Target IoStore directory index did not mount with the matched key.',
  'Malformed Texture package bytes',
  'No public AES key matched target GUID not-a-guid.',
  'No public AES key matched target GUID 11300E965C7BB8F8928C1086F06AEA5C. Pixel hash mismatch'
]) {
  const result = {};
  const runner = createTextureProofRunner(result, () => {});
  let genericRan = false;
  await runner.run('liveTexture', async () => { throw new Error(message); });
  await runner.run('genericTexture', async () => { genericRan = true; });
  assert.equal(genericRan, true, 'A failed canary must not suppress independent proof');
  assert.equal(result.textureProofStages.liveTexture.state, 'failed');
  assert.throws(() => runner.assertPassed(), AggregateError, 'Known-key/hash/parser failures remain hard failures');
}

const result = {};
const runner = createTextureProofRunner(result, () => {});
await runner.run('genericTexture', async () => { throw missingKey; });
assert.equal(result.textureProofStages.genericTexture.state, 'failed', 'Only the legacy canary may report external key unavailability');
assert.throws(() => runner.assertPassed(), AggregateError);

// runMain can report only a nonzero exit code; the managed canary's dedicated
// signal must come from this stage, never from an earlier worker.
const output = ['LIVE_TEXTURE_EXTERNAL_UNAVAILABLE|PUBLIC_AES_KEY_UNAVAILABLE|11300E965C7BB8F8928C1086F06AEA5C'];
const signalResult = {};
const signalRunner = createTextureProofRunner(signalResult, () => {}, () => output);
await signalRunner.run('liveTexture', async () => { throw new Error('Live Texture worker exited with 1'); });
assert.equal(signalResult.textureProofStages.liveTexture.state, 'failed', 'Old signals cannot excuse a new failure');
await signalRunner.run('relayTexture', async () => {
  output.push('LIVE_TEXTURE_EXTERNAL_UNAVAILABLE|PUBLIC_AES_KEY_UNAVAILABLE|11300E965C7BB8F8928C1086F06AEA5C');
  throw new Error('Relayed live Texture worker exited with 1');
});
assert.equal(signalResult.textureProofStages.relayTexture.state, 'external/unavailable');
assert.throws(() => signalRunner.assertPassed(), AggregateError, 'The earlier hard failure remains required');

for (const message of [
  'Live BuildPatch pixels must match the desktop and captured browser reference',
  'Target IoStore directory index did not mount with the matched key.',
  'Live Texture worker returned an invalid RGBA payload'
]) {
  const lines = [];
  const stageResult = {};
  const stageRunner = createTextureProofRunner(stageResult, () => {}, () => lines);
  await stageRunner.run('liveTexture', async () => {
    lines.push(output[0]);
    throw new Error(message);
  });
  assert.equal(stageResult.textureProofStages.liveTexture.state, 'failed', 'A console signal cannot excuse a concrete parser or pixel error');
  assert.throws(() => stageRunner.assertPassed(), AggregateError);
}
console.log('Independent Texture proof results passed: missing-key canaries are external; generic and keyed failures stay required.');
