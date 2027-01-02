// ADR-0060: without an archive system the browser draws the PDF to sign itself. Real pages are
// drawn from the built bundle under the platform CSP, with the network blocked.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { contentSecurityPolicy, fulfillDocumentWithCsp, offlinePassed, offlineReport, withDistServer, withOfflineBrowser } from "./offline-browser.mjs";

const arabicPdf = new URL("../../src/EgxGenesis.Api.Tests/Fixtures/text-ar.pdf", import.meta.url);

// A 64x64 red and blue checkerboard as a JPEG 2000 codestream.
const jpeg2000 = Buffer.from("/0//UQAvAAAAAABAAAAAQAAAAAAAAAAAAAAAQAAAAEAAAAAAAAAAAAADBwEBBwEBBwEB/1IADAAAAAEBBQQEAAD/XAAjIncedup26na8bwBvAG7iZ0xnTGdkUANQA1BFV9JX0ldh/2QAEQABS2FrYWR1LXY1LjIuMf+QAAoAAAAAA4kAAf+Tz8gUCI/F6QXH5AwE0N+oWk/H2AgKoDQQwPpBwPmBwPjBAAVAbQVBMQgJw+wDh9IOD5gQB+o/B+puBPrB8wOD5gcHzAgFVAsFVMwHs8Hyh4PlDwPjFBgq/fYUKUYOGbtwdkG9DXg9xMXzi7CeXMfYGx9gbD5hgBd++/Z5RQOWM1mwQBgLabNwrWmGwyRqU5LWFkyTLd4tL/oycoUWx9IuPpFQ+kaAGCxQ7KiuWAq/KZgOG+DJO6jNfuRzFaCMHY9JSuVpHgQpncD4j0Hyn4DNFwUZuYXDdRY1F01FsHfwHRj1NOoRURncPyajABuQKohZ9me3cu9vTJd0/RYopBEkY+DXDpXWnfw15s1IRxXYqT1U5LZ24427YgPD40cPjRweUBexG7mFw3UWNRdLpxq5oK9pW9tVaAbFdqbIuShDNR/DcYCWDsod4oJLEkMfLCAFUfkOYIWgPgzU3xDaoPYR/rENKxsXZBYWhKs9VOS2duONu2IBWYMqWjO83cPlSw+VPB8CYBcFGbmFw3UWNRco7AW7NK30nLWj17Hg0IeW5IisNYfsKI6lU64MGhXigksSQx8saK5vKGVfmEKT2kK0dQRqyj+ZcUn8cnJFqXtgD8gV2Kk9VOS2duPKW4mmwx47vMXgw+ByHwPQfAWAIUdDQNke8Pt4Kmgdhb3wDwODyNlYuJG+WrqyEgCeTRoNss7zLj5JFvCt2E46dFanbn51XHp1AY2eyCTGOxzAmRHM0z4Pz4GZ8DokDKMHglS1+ASp4mau2b8Z/rokn8xHP2awJAyjB4JUtfgEp2aYyPOsujzvNyk4IASwHIV1mNbHxM4+JpCqIWwH6T0d/1bPjbKZgu0MQEuMrFbyQ3qy5acsOgs/NZhFXvF7cTyz9V+xmuvarmuv6pVeAMgco+yz+vT6gHOnDFXLhX/rwgUDdMnROJqZA3XNaJMpvi97Cie2cqshyfmETe46MtizPSTGOxzAmRHM0zzBytBagDXxDt0JLDLQUclJ7Q0dlqhi4Jxf9POMjp4rwQ+h43KPtH7HHNc2oihzI8c0Mc0gNp0Q3QHgXLVJbBJ0sHuvpngYmu7Q7aZeS41jiU6KvGx+jKQIwIDJvGN6/e11inUSv73Wl2E562JmAi1C0nk6HIhRkx1BwrYVoDXxDt0JLdBE8VG1hESMjp9vDB0bPe16NYHh/9k=", "base64");

/** A 64x64 black square as JBIG2, the format scanners use for black and white pages. */
function jbig2() {
  const number = (value, size) => {
    const buffer = Buffer.alloc(size);
    buffer.writeUIntBE(value, 0, size);
    return buffer;
  };
  const segment = (id, type, data) => Buffer.concat([number(id, 4), Buffer.from([type, 0, 1]), number(data.length, 4), data]);
  // CCITT G4: the first row turns black at 0 and runs 64 pixels; 63 rows repeat it; end of block.
  const bits = `001${"00110101"}${"0000001111"}${"0000110111"}${"11".repeat(63)}${"000000000001".repeat(2)}`;
  const rows = Buffer.from(bits.match(/.{1,8}/g).map((byte) => parseInt(byte.padEnd(8, "0"), 2)));
  return Buffer.concat([
    segment(0, 48, Buffer.concat([number(64, 4), number(64, 4), Buffer.alloc(11)])),
    segment(1, 38, Buffer.concat([number(64, 4), number(64, 4), Buffer.alloc(9), Buffer.from([1]), rows])),
  ]);
}

/** One 200x200 page: the image fills the lower half, and Helvetica text has no embedded font. */
function scannedPdf(filter, colours, data) {
  const content = "q 200 0 0 100 0 0 cm /Im Do Q BT /F1 24 Tf 20 140 Td (SCANNED) Tj ET";
  const stream = (dictionary, body) => Buffer.concat([Buffer.from(`<<${dictionary}/Length ${body.length}>>stream\n`), body, Buffer.from("\nendstream")]);
  const objects = [
    Buffer.from("<</Type/Catalog/Pages 2 0 R>>"),
    Buffer.from("<</Type/Pages/Kids[3 0 R]/Count 1>>"),
    Buffer.from("<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R/Resources<</XObject<</Im 5 0 R>>/Font<</F1 6 0 R>>>>>>"),
    stream("", Buffer.from(content)),
    stream(`/Type/XObject/Subtype/Image/Width 64/Height 64/Filter/${filter}${colours}`, data),
    Buffer.from("<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>"),
  ];
  const parts = [Buffer.from("%PDF-1.5\n")];
  const offsets = [];
  let length = parts[0].length;
  objects.forEach((object, index) => {
    const part = Buffer.concat([Buffer.from(`${index + 1} 0 obj\n`), object, Buffer.from("\nendobj\n")]);
    offsets.push(length);
    length += part.length;
    parts.push(part);
  });
  const rows = offsets.map((offset) => `${String(offset).padStart(10, "0")} 00000 n \n`).join("");
  parts.push(Buffer.from(`xref\n0 7\n0000000000 65535 f \n${rows}trailer\n<</Size 7/Root 1 0 R>>\nstartxref\n${length}\n%%EOF`));
  return Buffer.concat(parts);
}

/** Draws the PDF on the sign page; returns a sampler of the drawn picture, in parts of its size. */
async function draw(pdf, check) {
  const offline = offlineReport();
  const loaded = [];
  await withDistServer((origin) => withOfflineBrowser(origin, offline, async (page) => {
    page.on("response", (response) => loaded.push(new URL(response.url()).pathname));
    // The bundle server of a deployment sends the CSP on every file, and a worker obeys its own.
    await page.route("**/*", async (route) => {
      if (route.request().resourceType() === "document") return fulfillDocumentWithCsp(route);
      const response = await fetch(route.request().url());
      await route.fulfill({
        status: response.status,
        headers: { "content-type": response.headers.get("content-type"), "content-security-policy": contentSecurityPolicy },
        body: Buffer.from(await response.arrayBuffer()),
      });
    });
    await page.route("**/api/sign/session", (route) => route.fulfill({ json: {
      taskName: "Sign", outcomes: ["Accept", "Reject"], savedImages: [], csrfToken: "t", expiresAt: "2099-01-01T00:00:00Z",
      signature: { methods: ["draw"], placementMode: "fixed", page: 1, x: 0.5, y: 0.9 },
      signatureState: { state: "ready", pageCount: 1 },
    } }));
    await page.route("**/api/sign/session/pages/1", (route) => route.fulfill({
      contentType: "application/pdf", headers: { "X-Signature-Intent": "5eed0000-0000-4000-8000-000000000001" }, body: pdf,
    }));
    await page.goto(`${origin}/sign.html`);
    const image = page.locator('img[src^="data:image/png"]');
    await image.waitFor();
    const sample = (left, top, width, height) => image.evaluate(async (element, [x, y, w, h]) => {
      await element.decode();
      const canvas = document.createElement("canvas");
      canvas.width = element.naturalWidth;
      canvas.height = element.naturalHeight;
      const context = canvas.getContext("2d");
      context.drawImage(element, 0, 0);
      const { data } = context.getImageData(x * canvas.width, y * canvas.height, w * canvas.width, h * canvas.height);
      let dark = 0;
      for (let i = 0; i < data.length; i += 4) if (data[i] + data[i + 1] + data[i + 2] < 200) dark++;
      return { dark: dark / (data.length / 4), first: [data[0], data[1], data[2]] };
    }, [left, top, width, height]);
    await check(sample, loaded);
  }));
  assert.ok(offlinePassed(offline), JSON.stringify(offline));
}

test("draws a real Arabic PDF", async () => {
  await draw(await readFile(arabicPdf), async (sample) => {
    // Its one line of text, at the top right; the rest of the page is empty.
    assert.ok((await sample(0.69, 0.045, 0.26, 0.025)).dark > 0.03, "the Arabic text is missing");
    assert.equal((await sample(0, 0.2, 1, 0.8)).dark, 0);
  });
});

test("draws a black and white scan and text whose font is not in the file", async () => {
  await draw(scannedPdf("JBIG2Decode", "/ColorSpace/DeviceGray/BitsPerComponent 1", jbig2()), async (sample, loaded) => {
    assert.ok((await sample(0.1, 0.6, 0.8, 0.3)).dark > 0.99, "the scan is missing");
    assert.ok((await sample(0, 0, 1, 0.45)).dark > 0.005, "the text is missing");
    assert.ok(loaded.some((path) => path.includes("/standard_fonts/")), loaded.join());
  });
});

test("draws a JPEG 2000 scan", async () => {
  await draw(scannedPdf("JPXDecode", "", jpeg2000), async (sample) => {
    const [red, , blue] = (await sample(0.375, 0.56, 0.01, 0.01)).first;
    const [red2, , blue2] = (await sample(0.125, 0.56, 0.01, 0.01)).first;
    assert.ok(red > 120 && blue < 90 && blue2 > 120 && red2 < 90, JSON.stringify({ red, blue, red2, blue2 }));
  });
});
