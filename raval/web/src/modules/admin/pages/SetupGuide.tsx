import { useEffect, useMemo } from "react";
import { Anchor, Card, Col, Row } from "antd";
import { useLocation } from "react-router";
import { DocMarkdown } from "@/components/DocMarkdown";
import { PageHeader } from "@/components/PageHeader";
import { parseDoc, plain } from "@/lib/markdownDoc";
import guide from "../../../../../docs/SETUP_WEB_FA.md?raw";

/** «راهنمای نسخهٔ وب»: docs/SETUP_WEB_FA.md, the same text as in the repository, where whoever runs the web edition is. */
export default function SetupGuidePage() {
  const { hash } = useLocation();
  const blocks = useMemo(() => parseDoc(guide), []);
  // the document's own title is the page's
  const [title, body] = blocks[0]?.type === "heading" && blocks[0].level === 1 ? [plain(blocks[0].text), blocks.slice(1)] : ["راهنمای راه‌اندازی نسخهٔ وب", blocks];
  useEffect(() => {
    if (hash) document.getElementById(decodeURIComponent(hash.slice(1)))?.scrollIntoView();
  }, [hash]);
  return (
    <div className="page">
      <PageHeader title={title} />
      <Row gutter={16}>
        <Col xs={0} lg={6}>
          <Anchor offsetTop={16} targetOffset={72} replace items={body.flatMap((b) => (b.type === "heading" && b.level === 2 ? [{ key: b.id, href: `#${b.id}`, title: plain(b.text) }] : []))} />
        </Col>
        <Col xs={24} lg={18}>
          <Card><DocMarkdown blocks={body} /></Card>
        </Col>
      </Row>
    </div>
  );
}
