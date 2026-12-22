# Benchmark — Fase 5: Hibernação Automática de Abas (`v0.7.0-alpha`)

> **Data:** 2026-12-22
> **Objetivo:** Medir com dados reais (PDFs reais e o mesmo `pdfium.dll` embarcado no WinPDF) quanto de RAM a hibernação de abas realmente economiza com 10 PDFs abertos e qual é o impacto na latência de troca de aba.

---

## 1. Ambiente e Corpus de Teste

- **Engine:** `pdfium.dll` (`bblanchon.PDFium.Win32`, x64, `7.512.064 bytes`) do build `WinPDF-0.7.0-alpha`.
- **Runtime:** `.NET 10.0` (Release, x64).
- **Corpus:** 10 PDFs reais locais (sem placeholders cloud-only), somando **55,14 MB** em disco e **1.236 páginas** no total:
  - *Codex_KCD2.pdf* (`22,81 MB`, 74 págs.)
  - *Anuário da Segurança Pública 2025.pdf* (`15,57 MB`, 436 págs.)
  - *Pedro_Henrique_Freitas_Fleck_P2.corrigido (1).pdf* (`4,97 MB`, 8 págs.)
  - *oneui_design_guide_eng.pdf* (`3,48 MB`, 93 págs.)
  - *P1_2024_2.pdf* (`2,63 MB`, 8 págs.)
  - *Aula 01 - Contextualização Histórica do Eletromagnetismo.pdf* (`2,49 MB`, 29 págs.)
  - *Frank Herbert - Duna.pdf* (`2,21 MB`, 566 págs.)
  - *Relatorio_Semana_13_Pedro_Henrique_Freitas_Fleck.pdf* (`0,71 MB`, 6 págs.)
  - *Guia de Provas e Resolucoes - Magnetostatica.pdf* (`0,23 MB`, 15 págs.)
  - *3-29588-Fuligem_-_743476.pdf* (`0,03 MB`, 1 pág.)

- **Metodologia:** `FPDF_InitLibrary()` aquecido com 1 abertura prévia. Após cada passo, `GC.Collect(2, Forced, blocking, compacting)` + `GC.WaitForPendingFinalizers()` e leitura de `PrivateMemorySize64` e `WorkingSet64`.
- **Nota sobre o `TileCache`:** No WinPDF real, `TileCache` já é **global e limitado** (`32 MB` / `64` miniaturas, `PdfiumPageCache` = `8` páginas) — portanto esses caches **não crescem linearmente por aba aberta**. O que cresce por aba é o handle nativo `FPDF_DOCUMENT` (+ buffers internos do PDFium) e o `DocumentViewModel` (~100–300 KB para livros grandes).

---

## 2. Resultados Individuais (Abertura + Metadados + Render da 1ª Página)

| Documento | Tamanho | Págs. | Load (Frio) | Meta (Frio) | Render (Frio) | Total (Frio) | Load (Quente) | Meta (Quente) | Render (Quente) | Total (Quente) | Δ Private |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Codex_KCD2.pdf | 22,81 MB | 74 | 744,9 ms | 1,1 ms | 13,0 ms | **758,9 ms** | 0,3 ms | 1,0 ms | 12,6 ms | **13,8 ms** | +1,05 MB |
| Anuário da Segurança Pública 2025.pdf | 15,57 MB | 436 | 32,2 ms | 181,9 ms | 111,6 ms | **325,8 ms** | 0,7 ms | 50,1 ms | 105,4 ms | **156,3 ms** | +12,21 MB |
| Pedro_Henrique…P2.corrigido (1).pdf | 4,97 MB | 8 | 60,4 ms | 0,1 ms | 60,9 ms | **121,4 ms** | 0,2 ms | 0,1 ms | 59,0 ms | **59,3 ms** | +2,28 MB |
| oneui_design_guide_eng.pdf | 3,48 MB | 93 | 0,7 ms | 3,8 ms | 2,4 ms | **6,9 ms** | 0,6 ms | 3,6 ms | 1,9 ms | **6,1 ms** | +0,96 MB |
| P1_2024_2.pdf | 2,63 MB | 8 | 0,3 ms | 0,1 ms | 42,0 ms | **42,5 ms** | 0,2 ms | 0,1 ms | 41,2 ms | **41,5 ms** | +0,61 MB |
| Aula 01 - Eletromagnetismo.pdf | 2,49 MB | 29 | 0,6 ms | 0,5 ms | 6,5 ms | **7,6 ms** | 0,5 ms | 0,5 ms | 6,3 ms | **7,4 ms** | +0,96 MB |
| Frank Herbert - Duna.pdf | 2,21 MB | 566 | 51,2 ms | 4,8 ms | 32,8 ms | **88,8 ms** | 0,5 ms | 3,6 ms | 6,8 ms | **10,8 ms** | +1,28 MB |
| Relatorio_Semana_13…pdf | 0,71 MB | 6 | 39,5 ms | 0,1 ms | 4,9 ms | **44,5 ms** | 0,3 ms | 0,1 ms | 4,7 ms | **5,2 ms** | +0,96 MB |
| Guia de Provas - Magnetostatica.pdf | 0,23 MB | 15 | 402,1 ms | 0,7 ms | 11,1 ms | **413,9 ms** | 0,2 ms | 0,3 ms | 8,1 ms | **8,5 ms** | +1,12 MB |
| 3-29588-Fuligem_-_743476.pdf | 0,03 MB | 1 | 0,2 ms | 0,0 ms | 7,2 ms | **7,4 ms** | 0,2 ms | 0,0 ms | 7,6 ms | **7,8 ms** | +4,91 MB* |

*\*Inclui alocação inicial de pool interno do alocador nativo do PDFium.*

- **Média de wake-up da hibernação (cache do SO quente):** **`31,7 ms`** (`Load` = `0,4 ms`!) — Mín: `5,2 ms` | Máx: `156,3 ms`.
- **Troca para aba já quente (sem hibernação):** **`~0 ms`** de I/O PDFium (apenas rebind de UI e restauração do scroll).

---

## 3. Comparativo de RAM — 10 PDFs Abertos

Baseline (`FPDF_InitLibrary`, 0 PDFs abertos): **`Private = 8,98 MB` | `WorkingSet = 31,27 MB`**

### Cenário 1: Abertura + 1ª página renderizada

| Configuração | Private Total | Δ vs Baseline | Economia vs 10 Quentes | WorkingSet | Economia WS |
|---|---:|---:|---:|---:|---:|
| **Sem hibernação (10 quentes, 0 hib.)** | 35,33 MB | +26,34 MB | — | 57,92 MB | — |
| **Hibernação `MaxWarmTabs = 3` (7 hib. incl. pesados)** | 18,78 MB | +9,80 MB | **16,55 MB (63%)** | 41,70 MB | **16,22 MB** |
| **Hibernação `MaxWarmTabs = 1` (9 hib.)** | 12,92 MB | +3,93 MB | **22,41 MB (85%)** | 36,02 MB | **21,91 MB** |
| **Tudo hibernado (0 quentes, 10 hib.)** | 12,20 MB | +3,21 MB | **23,13 MB (88%)** | 34,60 MB | **23,32 MB** |

### Cenário 2: Navegação realista (5 páginas renderizadas em cada um dos 10 PDFs)

| Configuração | Private Total | Δ vs Baseline | Economia vs 10 Quentes | WorkingSet | Economia WS |
|---|---:|---:|---:|---:|---:|
| **Sem hibernação (10 quentes, 0 hib.)** | 58,46 MB | +49,48 MB | — | 82,10 MB | — |
| **Hibernação `MaxWarmTabs = 3` (7 hib.)** | 46,59 MB | +37,61 MB | **11,87 MB (24%)** | 68,97 MB | **13,13 MB** |
| **Hibernação `MaxWarmTabs = 1` (9 hib.)** | 42,43 MB | +33,44 MB | **16,04 MB (32%)** | 65,05 MB | **17,05 MB** |
| **Tudo hibernado (0 quentes, 10 hib.)** | 38,14 MB | +29,16 MB | **20,32 MB (41%)** | 59,69 MB | **22,41 MB** |

> **Observação técnica crítica:** Mesmo fechando **todos os 10** `FPDF_DOCUMENT`, o `PrivateMemorySize64` permaneceu em **38,14 MB (+29,16 MB vs baseline)** após navegação em 5 páginas de cada PDF. Isso acontece porque o alocador interno do PDFium (**PartitionAlloc**) retém blocos liberados em cache para reuso rápido em vez de devolvê-los imediatamente ao Windows.

---

## 4. Análise e Recomendação

A estimativa anterior do plano ("20–120 MB por PDF") **não se confirmou na prática** no WinPDF:

1. **Economia real modesta:** Com **10 PDFs reais (55 MB em disco, 1.236 páginas)** abertos e navegados, a hibernação economiza entre **12 MB** (`MaxWarmTabs = 3`) e **20 MB** (`MaxWarmTabs = 0`) de `PrivateBytes` (mais ~1–3 MB de `DocumentViewModel`).
2. **Por que o WinPDF já é muito leve:** O `TileCache` global de `32 MB` / `64` miniaturas e o `PdfiumPageCache` de `8` páginas já impedem que o uso de RAM exploda conforme o usuário abre mais abas.
3. **Custo de latência real:**
   - Cache do SO quente: **`31,7 ms` em média** (imperceptível na maioria dos arquivos `< 5 MB`, entre `5–14 ms`), chegando a **`156,3 ms`** em PDFs grandes com muitos metadados/imagens (ex.: *Anuário 2025*).
   - Cache do SO frio / OneDrive / antivírus: picos reais de **`326–759 ms`** (*Codex_KCD2.pdf*, *Guia Magnetostática*).
   - Aba quente: **`~0 ms`** de I/O PDFium.

### Recomendação prática para a Fase 5
- **Opção recomendada (Equilíbrio):** Implementar hibernação **conservadora e opcional** — `MaxWarmTabs = 4` ou `5`, timeout de **10–15 minutos** de inatividade, apenas para abas limpas (`!HasUnsavedChanges`) e mantendo o processo em **0.0% CPU ocioso**. Na prática, evita desperdiçar RAM com 15+ abas esquecidas o dia todo sem causar travadinhas nas abas que o usuário realmente alterna.
- **Alternativa pragmática:** Como a economia média para 5–10 PDFs é de apenas ~12–20 MB, também é totalmente válido **priorizar apenas limpeza de memória ociosa** (já temos trim em janela minimizada / background) e deixar hibernação completa opcional nas Configurações (ou só ativá-la sob pressão de RAM / acima de `N` abas).

---

## 5. Teste Complementar — PDF Gigante (`153,48 MB`, 610 páginas)

Medição real nos 4 maiores PDFs disponíveis localmente (totalizando **205,91 MB** em disco, **1.211 páginas**):

| Documento | Tamanho | Págs. | Load (Frio) | Meta (Frio) | Render (Frio) | Total (Frio) | Total (Quente) | Δ Private |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| **Eletromagnetismo.Hayt.8ª Ed_text.pdf** | **153,48 MB** | 610 | **1.526,8 ms** | 65,1 ms | 188,2 ms | **1.780,1 ms** | **198,9 ms** | **+4,70 MB** |
| Codex_KCD2.pdf | 22,81 MB | 74 | 0,3 ms | 0,9 ms | 12,8 ms | 14,0 ms | 14,4 ms | +0,14 MB |
| Anuário da Segurança Pública 2025.pdf | 15,57 MB | 436 | 0,9 ms | 49,0 ms | 97,0 ms | 146,9 ms | 148,3 ms | **+11,00 MB** |
| Aula 11 - FPGA - Fernanda.pdf | 14,05 MB | 95 | 1,5 ms | 1,7 ms | 23,5 ms | 26,7 ms | 29,2 ms | +2,29 MB |

**Resultado após navegar em 5 páginas de cada um (205,91 MB em disco):**
- **Sem hibernação (`4` quentes):** `Private = 30,07 MB (+20,86 MB vs baseline)`
- **Hibernando o Hayt de 153 MB (`3` quentes):** `Private = 28,85 MB` — economia de apenas **`1,22 MB`** (só 1ª página: **`1,94 MB`**)!
- **Hibernando todos os 4 (`0` quentes):** `Private = 24,72 MB` — economia de apenas **`5,35 MB`** (vs `16,86 MB` antes de navegar, devido ao pool interno `PartitionAlloc` do PDFium).

### Por que um PDF de 153 MB usa apenas ~4,7 MB de RAM?
O PDFium faz **streaming/leitura sob demanda** (`FPDF_LoadDocument` lê apenas a tabela xref e objetos referenciados pela página atual — **não** carrega o arquivo inteiro na memória). O consumo real de RAM depende da **complexidade interna** (tabelas xref, fontes, imagens decodificadas), e não do tamanho em MB no disco — por isso o *Anuário 2025* (`15,57 MB`) usou **2,3× mais RAM** que o *Hayt* (`153,48 MB`).

**Conclusão reforçada:** Em PDFs gigantes, hibernar entrega **quase nenhum ganho extra de RAM (`~1–5 MB`)**, mas impõe um custo alto de reabertura (**`199 ms` quente** até **`1,78 s` frio** no Hayt). O `TileCache` global de `32 MB` + `PdfiumPageCache` de `8` páginas do WinPDF já fazem o trabalho pesado de conter a memória.
