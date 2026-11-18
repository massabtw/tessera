import type { Metadata } from "next";
import "./globals.css";

export const metadata: Metadata = {
  title: "TESSERA — Gêmeo Digital Urbano & Telemetria Zero-Knowledge",
  description:
    "Monitoramento tático 3D de filas urbanas e mobilidade em Curitiba com privacidade diferencial Planar Laplace e provas Schnorr P-256.",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="pt-BR" className="dark">
      <body className="bg-obsidian font-sans text-slate-100 antialiased selection:bg-cyan-500/30 selection:text-cyan-100">
        {children}
      </body>
    </html>
  );
}
