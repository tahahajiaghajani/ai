// Small editors of the designer's properties panel. Run: npx vitest run src/modules/process/designer
import { act } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { click, renderRoutes, waitFor } from "../testing";
import { ConnectorEditor, DurationInput, durationParts } from "./editors";

afterEach(() => { document.body.innerHTML = ""; });

const show = (node: React.ReactNode) => renderRoutes([{ path: "/", element: node }], "/");

describe("DurationInput", () => {
  it("reads one-part durations as number and unit, anything else as text", () => {
    expect(durationParts("P3D")).toEqual({ n: 3, unit: "D" });
    expect(durationParts("PT4H")).toEqual({ n: 4, unit: "H" });
    expect(durationParts("PT30M")).toEqual({ n: 30, unit: "M" });
    expect(durationParts("")).toEqual({ n: null, unit: "D" });
    expect(durationParts(undefined)).toEqual({ n: null, unit: "D" });
    expect(durationParts("P1DT4H")).toBeNull();
    expect(durationParts("PT1H30M")).toBeNull();
    expect(durationParts("P1DT2H30M")).toBeNull();
    expect(durationParts("${followUp}")).toBeNull();
  });

  it("shows a combined duration in full (P1DT4H is not «1 روز»), so editing cannot drop its hours", async () => {
    const onChange = vi.fn();
    const page = await show(<DurationInput value="P1DT4H" onChange={onChange} />);
    expect(page.div.querySelector(".ant-input-number")).toBeNull();
    expect(page.div.querySelector("input")!.value).toBe("P1DT4H");
    await page.unmount();
  });

  it("keeps the number and unit picker for one-part durations", async () => {
    const page = await show(<DurationInput value="PT4H" />);
    expect(page.div.querySelector<HTMLInputElement>(".ant-input-number input")!.value).toBe("4");
    expect(page.div.textContent).toContain("ساعت");
    await page.unmount();
  });
});

describe("ConnectorEditor and connections", () => {
  const connections = [{ name: "esb-core", title: "گذرگاه سرویس بانک", baseUrl: "https://esb.bank.local/api", values: ["wsPassword"] }];

  /** Opens an AntD select (mousedown on its root, as a pointer does) and clicks the option with that label. */
  async function pick(select: Element, label: string) {
    await act(async () => { select.dispatchEvent(new MouseEvent("mousedown", { bubbles: true })); });
    const option = () => [...document.querySelectorAll<HTMLElement>(".ant-select-item-option")].find((o) => o.title === label);
    await waitFor(() => !!option(), `the option «${label}»`);
    await click(option()!);
  }

  it("offers the connections the designer may use and names the chosen one in the task", async () => {
    const onChange = vi.fn();
    const page = await show(<ConnectorEditor value={{ type: "http", url: "customers/{{id}}" }} onChange={onChange} decisions={[]} connections={connections} />);
    const select = [...page.div.querySelectorAll(".ant-select")].find((s) => s.textContent!.includes("بدون اتصال"))!;
    await pick(select, "گذرگاه سرویس بانک (esb-core)");
    expect(onChange).toHaveBeenLastCalledWith({ type: "http", url: "customers/{{id}}", connection: "esb-core" });
    await page.unmount();
  });

  it("shows where calls through the connection go and the secret values it has", async () => {
    const page = await show(<ConnectorEditor value={{ type: "soap", connection: "esb-core", url: "ws/customer", envelope: "<p>{{secret.wsPassword}}</p>" }}
      onChange={() => {}} decisions={[]} connections={connections} />);
    expect(page.div.textContent).toContain("https://esb.bank.local/api");
    expect(page.div.textContent).toContain("{{secret.wsPassword}}");
    expect(page.div.querySelector(".ant-alert")).toBeNull();
    await page.unmount();
  });

  it("warns about credentials typed into the task, secrets without a connection and secrets the connection lacks", async () => {
    let page = await show(<ConnectorEditor value={{ type: "http", url: "https://esb.bank.local/api/x?pin={{secret.wsPassword}}", headers: { "X-Api-Key": "k-123" } }}
      onChange={() => {}} decisions={[]} connections={connections} />);
    expect(page.div.textContent).toContain("اعتبارنامه در مدل نوشته شده است");
    expect(page.div.textContent).toContain("سرآیند «X-Api-Key»");
    expect(page.div.textContent).toContain("فقط از اتصال خوانده می‌شوند");
    await page.unmount();

    page = await show(<ConnectorEditor value={{ type: "http", connection: "esb-core", url: "x?k={{secret.apiKey}}" }} onChange={() => {}} decisions={[]} connections={connections} />);
    expect(page.div.textContent).toContain("اتصال این مقدارهای محرمانه را ندارد: apiKey");
    await page.unmount();

    page = await show(<ConnectorEditor value={{ type: "http", connection: "gone", url: "x" }} onChange={() => {}} decisions={[]} connections={connections} />);
    expect(page.div.textContent).toContain("اتصال «gone» نیست یا استفاده از آن به شما سپرده نشده است.");
    await page.unmount();
  });
});
