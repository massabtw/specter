import type { Metadata } from "next";
import "./globals.css";

export const metadata: Metadata = {
  title: "Specter Studio — Cross-Stack Hypergraph & Differential Wiretap",
  description:
    "Semantic reverse engineering, cross-stack static analysis (SQL <-> Dapper <-> C# <-> TypeScript), blast radius simulation, and differential HTTP replay.",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="en" className="dark">
      <body className="min-h-screen bg-[#0A0D14] font-sans text-slate-100 antialiased selection:bg-cyan-500/30 selection:text-cyan-100">
        {children}
      </body>
    </html>
  );
}
