import "vazirmatn/Vazirmatn-font-face.css";
import "./styles/global.css";
import React from "react";
import ReactDOM from "react-dom/client";
import { App } from "./app/App";
import { reloadAfterUpgrade } from "./app/upgrade";

reloadAfterUpgrade();
ReactDOM.createRoot(document.getElementById("root")!).render(
  <React.StrictMode>
    <App />
  </React.StrictMode>,
);
