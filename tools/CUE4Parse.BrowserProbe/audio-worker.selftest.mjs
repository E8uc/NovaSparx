import assert from "node:assert/strict";
import fs from "node:fs";
import vm from "node:vm";

const source =
  fs.readFileSync(
    new URL(
      "./worker.js",
      import.meta.url
    ),
    "utf8"
  )
    .replace(
      /^import .*;\s*/,
      ""
    );

let args = null;
const imports = {};
const messages = [];

const context = {
  URL,
  Uint8Array,
  ArrayBuffer,
  Number,
  String,
  Error,
  JSON,
  atob:
    value =>
      Buffer.from(
        value,
        "base64"
      ).toString(
        "binary"
      ),
  fetch:
    async () => {},
  postMessage(
    message
  ) {
    messages.push(
      message
    );
  },
  location: {
    href:
      "https://example.org/worker.js?test=resolve-audio-relay&path=FortniteGame%2FContent%2FAudio%2FSW_Test.uasset&toc=pakchunk0.utoc"
  },
  dotnet: {
    withDiagnosticTracing() {
      return this;
    },

    async create() {
      return {
        runMain:
          async (
            _,
            value
          ) => {
            args =
              value;

            return 0;
          },

        getConfig:
          () => ({
            mainAssemblyName:
              "probe"
          }),

        setModuleImports:
          (
            name,
            value
          ) => {
            imports[
              name
            ] =
              value;
          }
      };
    }
  }
};

await vm.runInNewContext(
  `(async()=>{${source}})()`,
  context
);

assert.ok(
  args.includes(
    "--resolve-audio-path=FortniteGame/Content/Audio/SW_Test.uasset"
  ),
  "Audio mode must invoke the real browser audio runtime"
);

assert.equal(
  typeof imports[
    "audio-view"
  ]?.render,
  "function",
  "Worker must register the audio-view bridge"
);

const bytes =
  Buffer.from(
    "OggS-test-audio"
  );

imports[
  "audio-view"
].render(
  "OGG",
  bytes.toString(
    "base64"
  ),
  "FortniteGame/Content/Audio/SW_Test.uasset"
);

const audio =
  messages.find(
    message =>
      message?.type ===
      "audio"
  );

assert.ok(
  audio,
  "Audio bridge must post an audio message"
);

assert.equal(
  audio.format,
  "OGG"
);

assert.ok(
  audio.bytes instanceof
    ArrayBuffer,
  "Audio bridge must transfer an ArrayBuffer"
);

assert.equal(
  audio.bytes.byteLength,
  bytes.byteLength
);

console.log(
  "Audio Worker dispatch and transferable output regression passed"
);
