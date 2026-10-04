// The legacy canary selects a fixed container. Its exact missing-public-key
// guard is external availability; every other error remains a required failure.
const missingPublicKey = /^(?:[\w.]+: )?No public AES key matched target GUID ([0-9A-F]{32})\.$/mi;
const missingPublicKeySignal = /^LIVE_TEXTURE_EXTERNAL_UNAVAILABLE\|PUBLIC_AES_KEY_UNAVAILABLE\|([0-9A-F]{32})$/i;
const workerExitFailure = /^(?:Live Texture worker|Relayed live Texture worker) exited with [1-9]\d*$/;
const legacyCanaries = new Set(['liveTexture', 'relayTexture']);

export function createTextureProofRunner(result, report = console.log, readOutput = () => []) {
  const stages = result.textureProofStages = {};
  const failures = [];
  return {
    async run(name, proof) {
      const outputStart = readOutput().length;
      try {
        await proof();
        stages[name] = { state: 'passed' };
      } catch (error) {
        const message = String(error?.message || error);
        const unavailable = legacyCanaries.has(name) && (
          message.match(missingPublicKey) || workerExitFailure.test(message) && readOutput().slice(outputStart)
            .map(line => String(line).match(missingPublicKeySignal)).find(Boolean)
        );
        if (unavailable) {
          stages[name] = {
            state: 'external/unavailable',
            code: 'PUBLIC_AES_KEY_UNAVAILABLE',
            keyGuid: unavailable[1].toUpperCase(),
            error: message
          };
        } else {
          stages[name] = { state: 'failed', error: message };
          failures.push(error instanceof Error ? error : new Error(message));
        }
      }
      report('TEXTURE_PROOF_STAGE', JSON.stringify({ name, ...stages[name] }));
    },
    assertPassed() {
      if (failures.length) {
        throw new AggregateError(failures, 'Required Texture proof failed: ' +
          Object.entries(stages).filter(([, stage]) => stage.state === 'failed').map(([name]) => name).join(', '));
      }
    }
  };
}
