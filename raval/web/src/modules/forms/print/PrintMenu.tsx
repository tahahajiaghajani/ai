import { cloneElement, useState, type ReactElement } from "react";
import { Alert, Drawer, Dropdown, Empty, List, Space, Spin, Tag, message, type MenuProps } from "antd";
import { DownloadOutlined, FileTextOutlined, HistoryOutlined, PrinterOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, errorMessage } from "@/app/api";
import { useAuth } from "@/app/auth";
import { formatJalali } from "@/lib/jalali";
import { faNum } from "@/lib/persian";
import { printApi, printKeys } from "./api";

interface Props {
  formId: string;
  recordId: string;
  /** the record's owner, who prints it without «خروجی و چاپ» */
  ownerId?: string | null;
  /** «خروجی و چاپ» on the record */
  canExport: boolean;
  /** the record's workspace is archived: no new print, the earlier ones stay */
  frozen?: boolean;
  /** the button that opens the menu */
  children: ReactElement<{ loading?: boolean }>;
}

/**
 * «چاپ» of a record: a PDF the server makes — by the form's default print template, or one chosen — and keeps with the
 * record (audited, with a verification QR), drawn for the person printing: what they may see, masked as they see it.
 * «چاپ‌های پیشین» lists the prints kept, each file for whoever may see all it shows.
 */
export function PrintMenu({ formId, recordId, ownerId, canExport, frozen, children }: Props) {
  const { me } = useAuth();
  const qc = useQueryClient();
  const [busy, setBusy] = useState(false);
  const [history, setHistory] = useState(false);
  const allowed = canExport || (!!ownerId && ownerId === me.user.id);
  const templates = useQuery({ queryKey: printKeys.templates(formId), queryFn: () => printApi.templates(formId), enabled: allowed && !frozen });
  if (!allowed) return null;

  const print = async (templateId?: string) => {
    setBusy(true);
    try {
      await printApi.print(formId, recordId, templateId);
      qc.invalidateQueries({ queryKey: printKeys.prints(recordId) });
    } catch (e) {
      message.error(errorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const list = templates.data ?? [];
  const byDefault = list.find((t) => t.isDefault);
  const items: MenuProps["items"] = [
    ...(frozen ? [] : [
      { key: "print", icon: <PrinterOutlined />, label: byDefault ? `چاپ با «${byDefault.name}»` : "چاپ همهٔ فیلدها", onClick: () => print() },
      ...list.filter((t) => !t.isDefault).map((t) => ({ key: `template-${t.id}`, icon: <FileTextOutlined />, label: `چاپ با «${t.name}»`, onClick: () => print(t.id) })),
      { type: "divider" as const },
    ]),
    { key: "history", icon: <HistoryOutlined />, label: "چاپ‌های پیشین", onClick: () => setHistory(true) },
  ];

  return (
    <>
      <Dropdown menu={{ items }} trigger={["click"]} disabled={busy}>
        {cloneElement(children, { loading: busy })}
      </Dropdown>
      <PrintsDrawer formId={formId} recordId={recordId} open={history} onClose={() => setHistory(false)} />
    </>
  );
}

/** The prints kept with a record, newest first: by which template, of which version, by whom and when. */
function PrintsDrawer({ formId, recordId, open, onClose }: { formId: string; recordId: string; open: boolean; onClose: () => void }) {
  const prints = useQuery({ queryKey: printKeys.prints(recordId), queryFn: () => printApi.prints(formId, recordId), enabled: open });
  return (
    <Drawer title="چاپ‌های پیشین" open={open} onClose={onClose} size={520} destroyOnHidden>
      {prints.isLoading ? <Spin /> : prints.error ? <Alert type="error" title={errorMessage(prints.error)} /> : (
        <List
          dataSource={prints.data ?? []}
          locale={{ emptyText: <Empty description="این رکورد هنوز چاپ نشده است" /> }}
          renderItem={(p) => (
            <List.Item actions={p.canDownload && p.blobId ? [<a key="get" href={api.fileUrl(p.blobId, true)}><DownloadOutlined /> دریافت</a>] : []}>
              <List.Item.Meta
                title={<Space size={4} wrap>
                  {p.templateName ?? "همهٔ فیلدها"}
                  {p.current ? <Tag color="green">نسخهٔ کنونی</Tag> : <Tag>نسخهٔ {faNum(p.recordVersion)}</Tag>}
                </Space>}
                description={<span className="muted">{p.printedByName ?? "—"} · {formatJalali(p.printedAt, true)}</span>}
              />
            </List.Item>
          )}
        />
      )}
    </Drawer>
  );
}
