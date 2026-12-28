// Downloads one Fretformer 3 pack with Autochart's own installer (its pinned catalogue, sizes and SHA-256):
//   node ff3_models.cjs <engine source> <models folder> <user data folder> <pack id>
// The same call scripts/smoke-generate.cjs makes before a first run, without a song.
const path = require("path");

const [src, modelsFolder, userData, packId] = process.argv.slice(2);
const load = (name) => require(path.join(src, "electron", name));

(async () => {
  const settings = {
    projectsFolder: path.join(userData, "projects"), cacheFolder: path.join(userData, "cache"),
    modelsFolder, cloneHeroLibraryFolder: "", hardwareMode: "auto",
  };
  const hardware = await load("hardwareProbe.cjs").probeHardware(settings);
  const install = await load("assetInstaller.cjs").installAssets({
    ...settings, assetBaseUrl: "",
    effectiveHardwareMode: hardware?.effectiveHardwareMode || hardware?.selectedMode || "",
    selectedRuntimePack: hardware?.selectedRuntimePack || "",
  }, { packId });
  if (!install?.ok) throw new Error("la descarga no terminó");
  process.exit(0);
})().catch((e) => { console.error(e?.message || e); process.exit(1); });
