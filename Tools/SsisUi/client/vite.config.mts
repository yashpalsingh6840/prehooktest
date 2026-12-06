import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: Number(process.env.SSISUI_CLIENT_PORT ?? 5173),
    proxy: {
      "/api": `http://localhost:${process.env.SSISUI_PORT ?? 5174}`,
    },
  },
});
