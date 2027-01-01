// Which edition of the server this page came from (`edition` of GET /api/meta). The same web app is served by a Windows
// server of the organisation's own and by the web edition (docs/spec/WEB.md: a container that runs only while a request
// is there), which has no live hub, no loops of its own, a limit on a request's size, and no machine to administer.

let web = false;

/** AuthProvider tells it as soon as it has read /api/meta, before any page is rendered. */
export function setEdition(edition?: string): void {
  web = edition === "web";
}

export const isWeb = (): boolean => web;
