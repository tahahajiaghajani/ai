import { Button, Result } from "antd";
import { useNavigate } from "react-router";

export function NotFound() {
  const nav = useNavigate();
  return <Result status="404" title="صفحه پیدا نشد" extra={<Button onClick={() => nav("/")}>بازگشت به خانه</Button>} />;
}
