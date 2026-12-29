import { createAwAuiRuntime } from './_content/AwAUI.Browser/awaui-boot.js';

const runtime = await createAwAuiRuntime();
await runtime.runMain(runtime.getConfig().mainAssemblyName, []);
