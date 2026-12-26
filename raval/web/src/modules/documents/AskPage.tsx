// «پرسش از اسناد»: conversations on the side, the chat with streamed answers and citations, a library filter.
import { useState } from "react";
import { Button, Card, Col, Empty, Input, List, Modal, Popconfirm, Row, Select, Space, Spin, Tooltip, Typography, message, theme } from "antd";
import { DeleteOutlined, EditOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useNavigate, useParams } from "react-router";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { relativeTime } from "@/lib/jalali";
import { DocChat } from "./DocChat";
import type { Conversation, Library } from "./types";

export function AskPage() {
  const { token } = theme.useToken();
  const { conversationId } = useParams();
  const nav = useNavigate();
  const convs = useQuery({ queryKey: ["rag-conversations"], queryFn: () => api.get<Conversation[]>("/rag/conversations") });
  const libs = useQuery({ queryKey: ["libraries", "all"], queryFn: () => api.get<Library[]>("/libraries") });
  const [libraryIds, setLibraryIds] = useState<string[]>([]);
  const [renaming, setRenaming] = useState<{ id: string; title: string } | null>(null);
  const current = convs.data?.find((c) => c.id === conversationId);
  const aiLibraries = (libs.data ?? []).filter((l) => !l.aiOff);

  const rename = async () => {
    if (!renaming) return;
    try {
      await api.put(`/rag/conversations/${renaming.id}`, { title: renaming.title });
      setRenaming(null);
      await convs.refetch();
    } catch (e) {
      message.error(errorMessage(e));
    }
  };

  return (
    <div className="page">
      <PageHeader title="پرسش از اسناد" actions={<Button type="primary" icon={<PlusOutlined />} onClick={() => nav("/ask")}>گفت‌وگوی تازه</Button>} />
      <Row gutter={[16, 16]}>
        <Col xs={24} md={8} lg={6}>
          <Card size="small" title="گفت‌وگوها" styles={{ body: { padding: 0, maxHeight: "72vh", overflowY: "auto" } }}>
            {convs.isLoading ? <Spin style={{ margin: 16 }} /> : (
              <List
                size="small"
                dataSource={convs.data ?? []}
                locale={{ emptyText: <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="هنوز پرسشی نپرسیده‌اید" /> }}
                renderItem={(c) => (
                  <List.Item
                    style={{ cursor: "pointer", paddingInline: 12, background: c.id === conversationId ? token.controlItemBgActive : undefined }}
                    onClick={() => nav(`/ask/${c.id}`)}
                    actions={[
                      <Tooltip key="r" title="تغییر عنوان"><Button type="text" size="small" icon={<EditOutlined />} onClick={(e) => { e.stopPropagation(); setRenaming({ id: c.id, title: c.title ?? "" }); }} /></Tooltip>,
                      <Popconfirm key="d" title="این گفت‌وگو حذف شود؟" onConfirm={async (e) => {
                        e?.stopPropagation();
                        try {
                          await api.del(`/rag/conversations/${c.id}`);
                          if (c.id === conversationId) nav("/ask");
                          await convs.refetch();
                        } catch (err) {
                          message.error(errorMessage(err));
                        }
                      }}>
                        <Button type="text" size="small" danger icon={<DeleteOutlined />} onClick={(e) => e.stopPropagation()} />
                      </Popconfirm>,
                    ]}
                  >
                    <List.Item.Meta title={<Typography.Text ellipsis style={{ maxWidth: 180 }}>{c.title ?? "گفت‌وگو"}</Typography.Text>} description={relativeTime(c.updatedAt)} />
                  </List.Item>
                )}
              />
            )}
          </Card>
        </Col>
        <Col xs={24} md={16} lg={18}>
          <Card size="small" title={current?.title ?? "پرسش تازه"}
            extra={!conversationId && (
              <Select mode="multiple" allowClear style={{ minWidth: 280 }} placeholder="همهٔ کتابخانه‌ها" value={libraryIds} onChange={setLibraryIds}
                options={aiLibraries.map((l) => ({ value: l.id, label: l.name }))} maxTagCount="responsive" />
            )}>
            <DocChat
              key={conversationId ?? "new"}
              conversationId={conversationId ?? null}
              scope={libraryIds.length > 0 ? { libraryIds } : {}}
              onConversation={(cid) => { void convs.refetch(); nav(`/ask/${cid}`, { replace: true }); }}
            />
          </Card>
        </Col>
      </Row>
      <Modal title="عنوان گفت‌وگو" open={!!renaming} onCancel={() => setRenaming(null)} onOk={rename} okText="ذخیره" destroyOnHidden>
        <Space direction="vertical" style={{ width: "100%" }}>
          <Input value={renaming?.title} maxLength={200} onChange={(e) => setRenaming((r) => (r ? { ...r, title: e.target.value } : r))} onPressEnter={rename} />
        </Space>
      </Modal>
    </div>
  );
}
