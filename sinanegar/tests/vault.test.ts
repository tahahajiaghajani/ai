import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { contentRange, parseRange, resolveRange, sliceStream } from "@/lib/http-range";
import { clock, megabytes, partKindOf, sniffPart } from "@/lib/part-types";
import { presignS3 } from "@/lib/vault";

describe("S3 pre-signed addresses", () => {
  it("signs exactly as the reference AWS library does, for path-style and bucket-in-host stores", () => {
    // tests/fixtures/s3-presign.json was produced by botocore (generate_presigned_url) with a made-up key pair
    const vectors = JSON.parse(readFileSync(new URL("./fixtures/s3-presign.json", import.meta.url), "utf8")) as {
      endpoint: string; pathStyle: boolean; method: "GET" | "PUT" | "DELETE"; key: string; expires: number; region: string; bucket: string; date: string; url: string;
    }[];
    expect(vectors.length).toBeGreaterThanOrEqual(5);
    for (const v of vectors) {
      const now = new Date(v.date.replace(/^(\d{4})(\d{2})(\d{2})T(\d{2})(\d{2})(\d{2})Z$/, "$1-$2-$3T$4:$5:$6Z"));
      const mine = new URL(presignS3({ endpoint: v.endpoint, region: v.region, bucket: v.bucket, accessKey: "SNTESTACCESSKEY00001", secretKey: "sn-test-secret-key/not+real=0000000000000", pathStyle: v.pathStyle }, v.method, v.key, v.expires, now));
      const theirs = new URL(v.url);
      expect(mine.origin + mine.pathname, `${v.method} ${v.key}`).toBe(theirs.origin + theirs.pathname);
      expect(Object.fromEntries(mine.searchParams), `${v.method} ${v.key}`).toEqual(Object.fromEntries(theirs.searchParams));
    }
  });

  it("reproduces the example of the AWS Signature Version 4 documentation", () => {
    // the key pair below is the published sample of that documentation, not a real credential
    const url = presignS3(
      { endpoint: "https://s3.amazonaws.com", region: "us-east-1", bucket: "examplebucket", accessKey: "AKIAIOSFODNN7EXAMPLE", secretKey: "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", pathStyle: false },
      "GET",
      "test.txt",
      86400,
      new Date("2013-05-24T00:00:00.000Z"),
    );
    expect(url).toBe(
      "https://examplebucket.s3.amazonaws.com/test.txt?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request&X-Amz-Date=20130524T000000Z&X-Amz-Expires=86400&X-Amz-SignedHeaders=host&X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404",
    );
  });

  it("puts the bucket in the path for path-style stores and signs each method differently", () => {
    const c = { endpoint: "https://storage.example.ir/", region: "ir-thr-1", bucket: "sinanegar", accessKey: "AK", secretKey: "SK", pathStyle: true };
    const now = new Date("2026-12-15T10:00:00.000Z");
    const get = presignS3(c, "GET", "p/11111111-2222-4333-8444-555555555555/chapter 1.mp3", 600, now);
    const put = presignS3(c, "PUT", "p/11111111-2222-4333-8444-555555555555/chapter 1.mp3", 600, now);
    expect(get.startsWith("https://storage.example.ir/sinanegar/p/11111111-2222-4333-8444-555555555555/chapter%201.mp3?X-Amz-Algorithm=")).toBe(true);
    expect(get).toContain("X-Amz-Date=20261215T100000Z");
    expect(get.split("X-Amz-Signature=")[1]).toMatch(/^[0-9a-f]{64}$/);
    expect(get.split("X-Amz-Signature=")[1]).not.toBe(put.split("X-Amz-Signature=")[1]);
  });
});

describe("byte ranges", () => {
  it("reads the three forms and ignores what it does not understand", () => {
    expect(parseRange("bytes=0-1")).toEqual({ start: 0, end: 1 });
    expect(parseRange("bytes=500-")).toEqual({ start: 500 });
    expect(parseRange("bytes=-200")).toEqual({ suffix: 200 });
    expect(parseRange("bytes=0-1, 5-9")).toBeNull();
    expect(parseRange("items=0-1")).toBeNull();
    expect(parseRange("bytes=9-2")).toBeNull();
    expect(parseRange(null)).toBeNull();
  });

  it("resolves against the size and caps a long answer to the window", () => {
    expect(resolveRange({ start: 0, end: 1 }, 1000)).toEqual({ start: 0, end: 1 });
    expect(resolveRange({ start: 990 }, 1000)).toEqual({ start: 990, end: 999 });
    expect(resolveRange({ suffix: 100 }, 1000)).toEqual({ start: 900, end: 999 });
    expect(resolveRange({ start: 1000 }, 1000)).toBeNull();
    expect(resolveRange({ start: 0 }, 1000, 256)).toEqual({ start: 0, end: 255 });
    expect(resolveRange({ start: 900 }, 1000, 256)).toEqual({ start: 900, end: 999 });
    expect(contentRange({ start: 0, end: 255 }, 1000)).toBe("bytes 0-255/1000");
  });

  it("cuts a range out of a stream that starts at zero", async () => {
    const chunks = [new Uint8Array([0, 1, 2, 3]), new Uint8Array([4, 5, 6]), new Uint8Array([7, 8, 9])];
    const source = new ReadableStream<Uint8Array>({
      pull(c) {
        const next = chunks.shift();
        if (next) c.enqueue(next);
        else c.close();
      },
    });
    const out: number[] = [];
    const reader = sliceStream(source, 3, 7).getReader();
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      out.push(...value);
    }
    expect(out).toEqual([3, 4, 5, 6, 7]);
  });
});

describe("parts of a digital work", () => {
  it("tells audio from documents by the name and checks the first bytes", () => {
    expect(partKindOf("chapter-1.MP3")).toBe("audio");
    expect(partKindOf("book.m4b")).toBe("audio");
    expect(partKindOf("book.epub")).toBe("file");
    expect(partKindOf("virus.exe")).toBeNull();
    expect(sniffPart("mp3", new TextEncoder().encode("ID3\u0004\u0000\u0000\u0000"))).toBe(true);
    expect(sniffPart("mp3", new Uint8Array([0xff, 0xfb, 0x90, 0x00]))).toBe(true);
    expect(sniffPart("mp3", new TextEncoder().encode("<html>"))).toBe(false);
    expect(sniffPart("pdf", new TextEncoder().encode("%PDF-1.7"))).toBe(true);
    expect(sniffPart("epub", new Uint8Array([0x50, 0x4b, 0x03, 0x04]))).toBe(true);
    expect(sniffPart("m4a", new TextEncoder().encode("\u0000\u0000\u0000 ftypM4A \u0000"))).toBe(true);
    expect(sniffPart("ogg", new TextEncoder().encode("OggS\u0000"))).toBe(true);
  });

  it("writes lengths and sizes for people", () => {
    expect(clock(185)).toBe("3:05");
    expect(clock(3725)).toBe("1:02:05");
    expect(megabytes(5_400_000)).toBe("5.1 MB");
    expect(megabytes(0)).toBe("");
  });
});
