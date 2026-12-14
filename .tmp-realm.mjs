import { readFileSync, writeFileSync } from "node:fs";

const main = readFileSync(".tmp-main-realm.json", "utf8");
const current = JSON.parse(readFileSync(".tmp-mine-realm.json", "utf8"));

const indented = (prefix, value) =>
  prefix + JSON.stringify(value, null, 2).split("\n").join("\n  ");

const scalars = ["browserFlow", "bruteForceProtected", "permanentLockout", "failureFactor",
  "waitIncrementSeconds", "maxFailureWaitSeconds", "maxDeltaTimeSeconds"]
  .map((key) => `  ${JSON.stringify(key)}: ${JSON.stringify(current[key])},`)
  .join("\n");
const roles = indented('  "roles": ', current.roles) + ",";
const flows = indented('  "authenticationFlows": ', current.authenticationFlows) + ",";
const config = indented('  "authenticatorConfig": ', current.authenticatorConfig) + ",";

const marker = '  "ssoSessionMaxLifespan": 28800,';
const at = main.indexOf(marker);
if (at < 0) throw new Error("marker missing");
let text = main.slice(0, at + marker.length) + "\n" + scalars + "\n" + roles + main.slice(at + marker.length);

const clientsMarker = '  "clients": [';
const clientsAt = text.indexOf(clientsMarker);
if (clientsAt < 0) throw new Error("clients missing");
text = text.slice(0, clientsAt) + flows + "\n" + config + "\n" + text.slice(clientsAt);

writeFileSync("docker/keycloak/egx-genesis-realm.json", text);
console.log("written");
