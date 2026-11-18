import type { Config } from "tailwindcss";

const config: Config = {
  content: [
    "./src/pages/**/*.{js,ts,jsx,tsx,mdx}",
    "./src/components/**/*.{js,ts,jsx,tsx,mdx}",
    "./src/app/**/*.{js,ts,jsx,tsx,mdx}",
  ],
  theme: {
    extend: {
      colors: {
        obsidian: "#090B10",
        tactical: {
          panel: "#0E131D",
          surface: "#141B29",
          border: "#1F2A3D",
          cyan: "#06B6D4",
          amber: "#F59E0B",
          crimson: "#EF4444",
          emerald: "#10B981",
        },
      },
      fontFamily: {
        sans: ["var(--font-inter)", "system-ui", "sans-serif"],
        mono: ["var(--font-jetbrains)", "ui-monospace", "SFMono-Regular", "monospace"],
      },
      boxShadow: {
        glow: "0 0 24px -4px rgba(6, 182, 212, 0.25)",
        crimsonGlow: "0 0 24px -4px rgba(239, 68, 68, 0.35)",
      },
    },
  },
  plugins: [],
};

export default config;
