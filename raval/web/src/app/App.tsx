import { useEffect } from "react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { App as AntApp, ConfigProvider } from "antd";
import { createBrowserRouter, RouterProvider } from "react-router";
import { AuthProvider } from "./auth";
import { AppShell } from "./AppShell";
import { allPublicRoutes, allRoutes } from "./modules";
import { NotFound } from "@/components/NotFound";
import { persianPagerDigits } from "./pager";
import { appConfig } from "./theme";

const queryClient = new QueryClient({
  defaultOptions: {
    queries: { staleTime: 15_000, refetchOnWindowFocus: false, retry: (n, e: any) => n < 2 && !(e?.status >= 400 && e?.status < 500) },
  },
});

const router = createBrowserRouter([
  // pages for anyone, signed in or not (a printed record's verification): no sign-in, no shell
  ...allPublicRoutes(),
  {
    path: "/",
    element: <AuthProvider><AppShell /></AuthProvider>,
    children: [...allRoutes(), { path: "*", element: <NotFound /> }],
  },
]);

export function App() {
  // the page numbers AntD writes into its pagers' titles and aria-labels get Persian digits (pager.ts)
  useEffect(() => persianPagerDigits(document.body), []);
  return (
    <ConfigProvider {...appConfig}>
      <AntApp>
        <QueryClientProvider client={queryClient}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </AntApp>
    </ConfigProvider>
  );
}
