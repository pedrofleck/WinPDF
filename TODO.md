# WinPDF — Quality of Life (QoL) & Polish Roadmap (Pre-Step 4)

Checklist de melhorias de usabilidade, ergonomia visual (Fluent 2 / Grid de 4px) e recursos essenciais de leitura e edição do WinPDF.

---

## 📦 Etapa QoL 1: Barra de Status Inferior Nativa (Estilo Paint / Fotos / Notepad)
- [x] **Remoção dos Controles Antigos:**
  - Remover o seletor de páginas da barra de título superior (`MainWindow.xaml`), mantendo apenas o nome do documento limpo e centralizado.
  - Remover a pílula flutuante de zoom do `DocumentView.xaml`.
- [x] **Barra de Status Inferior Nativa (32 DIPs em Mica):**
  - Criar uma Status Bar fixa na base da janela com `Height="32"` integrada ao backdrop Mica (visível quando um documento está aberto e fora do modo Tela Cheia/Slides).
  - **Alinhados à Esquerda:**
    - Seletor de página compacto estilo *"Inline Pill"* (`Página [ X ] de Y`): `<TextBox>` camaleão com `Height="24"`, `MinHeight="24"`, largura adaptativa (`MinWidth="34"`, `MaxWidth="56"`), auto-select ao focar/clicar (ou via `Ctrl+G`), confirmação com `Enter` e cancelamento com `Esc`.
    - Divisor vertical `|`.
    - Tag de formato `PDF` (preparado para futuros formatos).
    - Divisor vertical `|`.
    - Botão sutil unificado `[ ⓘ  [Ícone Tamanho]  X.X MB/KB ]` (os 3 elementos juntos formam um único botão clicável que abre as **Propriedades do Documento** `Alt+Enter`).
  - **Alinhados à Direita:**
    - `[ToggleButton: Exibição Dupla (Duas Páginas on/off)]`
    - Divisor vertical `|`
    - `[ToggleButton: Rolagem Contínua (Contínuo on/off)]`
    - Divisor vertical `|`
    - `[Botão Fit Vertical (Ajustar à Página)]` `.` `[Botão Fit Horizontal (Ajustar à Largura)]` `.` `[ComboBox/DropDown de Zoom (100% ▾)]` `.` `[Botão - Zoom]` `.` `[Slider Horizontal Compacto de Zoom]` `.` `[Botão + Zoom]`
    - Divisor vertical `|`
    - `[Botão Apresentação de Slides (F5)]` `.` `[Botão Tela Cheia (F11)]`

---

## 📦 Etapa QoL 2: Matriz de Modos de Exibição, Preservação de Estado e Splitter Limpo
- [x] **Matriz Funcional de Modos de Exibição (2×2 via Toggles da Barra Inferior):**
  - **Contínuo ON + Duplo OFF:** Rolagem vertical contínua de 1 coluna.
  - **Contínuo OFF + Duplo OFF:** Modo Slide / Página Única (com *swipe* horizontal em telas de toque e botões discretos `<` e `>` nas extremidades esquerda/direita ao passar o mouse).
  - **Contínuo ON + Duplo ON:** Rolagem vertical contínua exibindo pares de páginas lado a lado.
  - **Contínuo OFF + Duplo ON:** Modo Livro paginado exibindo 2 páginas lado a lado por vez.
- [x] **Preservar Posição e Estado do Documento ao Abrir/Fechar Configurações:**
  - Manter `CurrentPageIndex`, `VerticalOffset`, `HorizontalOffset` e `ZoomFactor` intactos ao alternar para a `SettingsView` e voltar.
- [x] **Divisor da Barra Lateral (Splitter) Invisível:**
  - Remover a pílula visual aparente do `SplitterContainer`, mantendo apenas a área transparente de redimensionamento (`SizeWestEast`).

---

## 📦 Pacote QoL 3: Barra Lateral 2.0 (2 Colunas, Proporção Real e Sincronização)
- [x] **Layout de 2 Colunas para Miniaturas:** Expandir a barra lateral esquerda para exibir 2 tiles por linha.
- [x] **Proporção Real da Página nas Miniaturas:** Respeitar o `AspectRatio` real (`WidthPt / HeightPt`) de cada folha sem forçar A4.
- [x] **Sincronização Automática da Barra Lateral:** Acompanhar a página atual com `ScrollIntoView` suave durante a rolagem do documento.
- [x] **Modo Noturno de Leitura na GPU (Inversão Inteligente via Win2D).**
- [x] **Modo Noturno nas Miniaturas da Barra Lateral:** Propagar `IsNightMode` para `Thumbnails` no `DocumentViewModel` e aplicar inversão instantânea RGB bit a bit (`pixel ^ 0x00FFFFFF`) no `ThumbnailPresenter` (preservando o cache sem re-renderização no PDFium).

---

## 📦 Pacote QoL 4: Teclado, Botão Direito, Modo Noturno e Pesquisa
- [x] **Correção de Foco e Controle por Teclas Direcionais (`Up`, `Down`, `Left`, `Right`).**
- [x] **Atalhos Clássicos:** `PageDown`/`PageUp`, `Espaço`/`Shift+Espaço`, `Home`/`End`, `Ctrl+Roda do Mouse`, `Ctrl+0`, `F11`, `F5`, `Ctrl+R` / `Ctrl+Shift+R`.
- [x] **Menu de Contexto (Botão Direito do Mouse na Página).**
- [x] **Botão de Pesquisa no Documento Funcional (Ctrl + F):** Botão de pesquisa abre uma barra no topo da interface, logo abaixo da titlebar e centralizada, com uma barra de busca, botões anterior e próximo e botão para diferenciar maiúscula de minúscula.

---

## 📦 Pacote QoL 5: Persistência em Disco, Reabrir Último Documento, Metadados e Arquivos
- [x] **Persistência de Configurações em Disco (`%LOCALAPPDATA%\WinPDF\settings.json`).**
- [x] **Opção "Reabrir último documento ao iniciar" nas Configurações.**
- [x] **Lembrar Última Página por Documento:** Retoma a leitura na última página visualizada de cada documento ao reabri-lo.
- [x] **Manter Nível de Zoom por Documento:** Preserva e restaura o nível de zoom individual de cada documento ao reabri-lo.
- [x] **Seção "Avançado" nas Configurações:** Seletor de idioma de exibição do aplicativo com "Padrão do Sistema", separador e opções em ordem alfabética ("English", "Português (Brasil)").
- [x] **Propriedades do Documento Reais (`Alt+Enter` e Clique na Barra Inferior via `FPDF_GetMetaText` em Diálogo Nativo Modal estilo Reprodutor Multimídia com obscurecimento de fundo e coluna única).**
- [x] **Ações de Arquivo (`Ctrl+S` Salvar Como via `FPDF_SaveAsCopy` e `Ctrl+Shift+N` Abrir uma Cópia).**
- [x] **Impressão**: abrir a janela de impressão traz a janela nativa do Windows (`PrintManagerInterop` + `PrintDocument` com Preview ao vivo e fallback Win32).

---

## 📦 Seleção e Pesquisa de Texto (PDFium Text APIs + Highlight na GPU)
- [x] **Interop Nativo de Texto e Busca (`PdfiumNative.cs`):**
  - Mapear as APIs de página de texto do PDFium: `FPDFText_LoadPage`, `FPDFText_ClosePage`, `FPDFText_CountChars`, `FPDFText_GetCharIndexAtPos`, `FPDFText_GetText`, `FPDFText_CountRects`, `FPDFText_GetRect` e `FPDFText_GetBoundedText`.
  - Mapear as APIs de busca: `FPDFText_FindStart`, `FPDFText_FindNext`, `FPDFText_FindPrev`, `FPDFText_GetSchResultIndex`, `FPDFText_GetSchCount` e `FPDFText_FindClose`.
- [x] **Motor de Busca Real no Documento (`Ctrl + F` / `F3` / `Shift + F3`):**
  - Executar a varredura de texto de todas as páginas em background na thread dedicada do `PdfiumEngine` sem bloquear a UI Thread.
  - Extrair os retângulos delimitadores (`Rect` em coordenadas PDF convertidos para DIPs via `PageCoordinateTransform`) de cada ocorrência encontrada.
  - Renderizar o destaque (*highlight*) das ocorrências no `PdfPageCanvas` via Win2D (amarelo translúcido para ocorrências na página e laranja/azul de destaque para a ocorrência ativa).
  - Exibir o contador real (`X de Y`) na barra flutuante de pesquisa (`FloatingSearchBar`) e rolar automaticamente a página/viewport até centralizar a ocorrência ativa ao clicar em Anterior/Próximo (`Enter` / `Shift+Enter`).
- [x] **Seleção Interativa de Texto com o Mouse e Cópia (`Ctrl + C`):**
  - Detectar quando o cursor passa sobre caracteres de texto (`FPDFText_GetCharIndexAtPos`) e alternar o cursor do mouse para `IBeam` (quando `ViewModel.ActiveTool == AnnotationTool.Select`).
  - Permitir clicar e arrastar na página (e duplo clique para selecionar palavra inteira) calculando os retângulos selecionados via `FPDFText_CountRects` e `FPDFText_GetRect`.
  - Desenhar a camada de seleção azul translúcida com cantos suaves sobre o texto no `PdfPageCanvas`.
  - Habilitar `Ctrl + C` e a opção **"Copiar"** no menu de contexto do botão direito, extraindo a string UTF-16 selecionada via `FPDFText_GetText` e enviando para o `Clipboard` do Windows.
- [x] **Links Clicáveis Internos e Externos (`FPDFLink_*`):**
  - Mapear `FPDFLink_GetLinkAtPoint`, `FPDFLink_GetDest` e `FPDFLink_GetAction` para permitir clicar em links de sumário/rodapé dentro da página (navegando para a página destino) ou abrir URLs externas no navegador com confirmação.

---

## 📦 Experiência de Toque e Gestos (`v0.5.x` — Concluído)
- [x] **Deslize Lateral Interativo de Slides (Modo Não Contínuo e Apresentação `F5`):**
  - Gesto de arraste horizontal com 1 dedo na tela sensível ao toque e 2 dedos no Precision Touchpad (`AdjacentSlidePreviewContainer` com prefetch via `TileCache` Nível 0 e `s_slideBuffer`).
  - Resistência elástica de borda (*rubber-banding*) na primeira/última página e física de *commit* vs. *bounce-back* suave (`CubicEase.EaseOut`), mantendo teclado, roda do mouse e botões laterais instantâneos.
- [x] **Seleção de Texto por Toque (Segurar ~320 ms e Arrastar) + Barra Flutuante Nativa (`CommandBarFlyout`):**
  - Reconhecimento de *long-press* sobre texto sem interferir na rolagem rápida por toque, alças de ajuste de início/fim (`TouchSelectionStartHandle` / `TouchSelectionEndHandle`) e `TouchSelectionCommandBarFlyout` acima da seleção (expandido na `v0.6.0-alpha.6` com Copiar, Marca-texto, Comentário, Sublinhado, Tachado, Sublinhado Ondulado e 6 cores).
  - *Long-press* em área vazia da página abre criação de nota de comentário (`FPDF_ANNOT_TEXT`).
- [x] **Barra de Rolagem Vertical Assistida para Toque (*Touch Scroll Scrubber*):**
  - Pílula Acrylic nativa (`TouchScrollScrubberContainer` / `TouchScrollPill`) exibida exclusivamente ao interagir por toque no modo Contínuo, com *fast scrubbing* 1:1, bolha de página ao vivo (`TouchScrollPageBubble`) e *auto-hide* após `2.2 s`.

---

## 📦 Anotações de Texto, Comentários, Formas Externas, Undo e Assinaturas Digitais (`v0.6.0-alpha.6` — Concluído)
- [x] **Interop Nativo de Anotações, Form XObjects e FormFill do PDFium (`PdfiumNative.cs`, `PdfiumEngine.cs`):**
  - Mapeamento completo de `FPDFPage_GetAnnotCount`, `FPDFPage_GetAnnot`, `FPDFPage_CloseAnnot`, `FPDFPage_CreateAnnot`, `FPDFPage_RemoveAnnot`, `FPDFAnnot_*`, `FPDFAnnot_SetAP` / `FPDFAnnot_GetAP`, `FPDFPath_*`, `FPDFFormObj_CountObjects` / `FPDFFormObj_GetObject`, `FPDFDOC_InitFormFillEnvironment` e `FPDF_FFLDraw`.
- [x] **Marcações de Texto (`Highlight`, `Underline`, `Squiggly`, `StrikeOut`) e 6 Cores Padrão:**
  - Marca-texto com `/AP` em modo `/BM /Multiply` (`ca 0.42`) e espaçamento vertical óptico (`-6%` na base e `+10%` no topo); Sublinhado (`-6%` abaixo da base), Sublinhado Ondulado (senoide contínua com ícone nativo `PathIcon` de `W` ondulado) e Tachado (`42%` da altura).
  - 6 cores predefinidas: Amarelo (`#FFFFE620`), Verde (`#FF4CD964`), Azul (`#FF4DA6FF`), Rosa (`#FFFF66B2`), Laranja (`#FFFF9F40`) e Vermelho (`#FFF24C4C`). Escolher uma cor nos menus apenas altera a cor ativa padrão sem criar marcação prematuramente.
- [x] **Notas de Comentário em Balão de Fala (`FPDF_ANNOT_TEXT`) e Menus Flutuantes Contextuais:**
  - Ícone vetorial `22×22 pt` de balão de fala criado via barra superior, botão direito em área vazia da página ou *long-press* de toque.
  - `MouseSelectionFlyout` compacto (ícones lado a lado + 6 cores) ao clicar com o botão direito sobre texto selecionado.
  - `AnnotationQuickBarFlyout` em Acrylic deslocado `20 DIPs` acima/abaixo da anotação (prevenindo exclusão acidental em duplo clique) e `AnnotationEditorFlyout` enxuto (botão único `×` no topo, Salvar + Excluir à esquerda na base e 6 cores à direita).
- [x] **Manipulação de Formas e Escritas de Outros Leitores (Mover, Copiar, Recortar e Colar):**
  - Arraste interativo (`AnnotationMoved` + `AnnotationDragGhostBorder`) e `Ctrl+C` / `Ctrl+X` / `Ctrl+V` para anotações não-textuais (`Ink`, `Square`, `Circle`, `Line`, `Polygon`, `PolyLine`, `FreeText`, `Stamp`), preservando cor e espessura originais de `Form XObjects` aninhados e colando exatamente na posição do último clique do mouse (`MouseClickedOnPage` + rastreamento de *light-dismiss*).
- [x] **Aba Lateral de Anotações Sem Flicker (`AnnotationsTabPage.xaml`) e Undo de 40 Níveis (`Ctrl + Z`):**
  - Atualização diferencial in-place de `AnnotationsSummary` (sem piscar ao mover ou trocar cor) com animações `AddDeleteThemeTransition` e `RepositionThemeTransition` ao criar/excluir.
  - Histórico `_annotationUndoStack` (até 40 ações) revertendo criação, edição de texto/cor, movimentação, recorte, colagem e exclusão com `Ctrl + Z`.
- [x] **Inspeção Universal de Assinaturas Digitais PKCS#7 e Carimbos Visuais (`PdfSignatureInspector.cs`):**
  - Renderização de carimbos visuais (`/FT /Sig`) no documento via `FPDF_FFLDraw`, indicador discreto na barra de status ao lado do tamanho do arquivo e exibição detalhada no diálogo unificado de **Propriedades do Documento** (`Alt+Enter` ou clique na barra de status / carimbo).

---

## 📦 Série `v0.6.1` – `v0.6.3`: Caneta, Borracha, Formas, Inserir, Logs e Traduções (Concluído)
- [x] **Desenho Livre com Caneta / Tinta (`AnnotationTool.Pen`) e Borracha (`AnnotationTool.Eraser`):**
  - Overlay dedicado (`TouchInkDrawOverlay`), processamento vetorial unificado WYSIWYG entre *wet ink* e *dry ink* (`InkStrokeProcessor`), sensibilidade à pressão e cursor de hover da S Pen, rejeição de palma, modo **Desenhar com toque** (`IsTouchDrawingEnabled`) e alternância automática do botão/borracha da S Pen (`PenEraserStateResolver`).
  - Borracha (`AnnotationTool.Eraser`) com modos de apagar traço inteiro ou por segmento e Undo/Redo agrupado por gesto.
- [x] **Ferramenta de Formas Vetoriais (`AnnotationTool.Shape`):**
  - Desenho de Retângulo, Elipse, Linha e Seta via `TouchShapeDrawOverlay` (mouse, toque e caneta), com espessura configurável (`StrokeThicknessPt`), 7 cores predefinidas, mover/redimensionar/copiar/colar e Undo/Redo.
- [x] **Redo (`Ctrl + Y` / `Ctrl + Shift + Z`), Salvamento Direto (`Ctrl + S`) e Aviso de Alterações Não Salvas:**
  - Pilha de Undo/Redo sincronizada (botões `TitleBarUndoBtn` + `TitleBarRedoBtn` alinhados sem deslocamento para evitar *misclicks*) e itens no menu de contexto.
  - Salvamento direto no arquivo atual (`Ctrl + S`) serializado com `_saveGate` (com fallback automático para *Salvar como* em arquivos somente leitura ou bloqueados), opção de salvamento automático e diálogo de confirmação ao fechar com `HasUnsavedChanges == true`.
- [x] **Menu Inserir na Barra Superior (`v0.6.1` – `v0.6.2` — Comentário, Texto, Imagem e Assinatura):**
  - Novo botão `+` (`InsertMenuBtn` em `MainWindow.xaml` entre o lápis e o menu `...`) separando inserção de objetos das ferramentas de traço do lápis.
  - **Adicionar comentário** (`StartInsertCommentCommand`), **Adicionar texto** (`StartInsertTextCommand` com editor inline, mini-barra Acrylic e gravação vetorial `FPDF_ANNOT_STAMP`), **Inserir imagem** (`StartInsertImageCommand` com transparência PNG, arraste, redimensionamento pelos 4 cantos, Copiar/Recortar/Colar e Undo/Redo) e **Inserir assinatura** (`StartInsertSignatureCommand` + `SignaturePickerDialog` com galeria de assinaturas salvas, desenho livre com cores, importação de imagem com aviso de fundo opaco e carimbo redimensionável `FPDF_ANNOT_STAMP`).
- [x] **Configurações de Anotação (`SettingsViewModel.cs` / `SettingsView.xaml`):**
  - Opções dedicadas de **Desenhar com toque por padrão** (`DefaultTouchDrawing`), **Salvamento automático** com intervalo configurável (`AutoSaveEnabled` / `AutoSaveIntervalSeconds`) e **Tempo de agrupamento de traços de tinta** (`InkStrokeGroupingTimeoutMs`).
- [x] **Logs de Diagnóstico (`DiagnosticLogService`) e 14 Traduções em Fase Beta (`v0.6.3`):**
  - Acesso aos logs nas Configurações com sanitização de PII, rotação limitada a `2 MB`, exportação de relatório, abertura de issue pré-preenchida no GitHub e aviso pós-crash (visíveis apenas em builds Alpha/Beta).
  - 14 idiomas Beta (`de-DE`, `es-ES`, `es-419`, `fr-FR`, `it-IT`, `nl-NL`, `pl-PL`, `tr-TR`, `ru-RU`, `uk-UA`, `zh-CN`, `zh-TW`, `ja-JP`, `ko-KR`) com seletor `EnableAiBetaTranslations`, fluxo Git-nativo (`translations/*.json`, `tools/Sync-Translations.ps1`, `TRANSLATING.md`) e aviso de traduções Beta.
- [x] **Refinamentos Visuais, Tela Cheia, Touchpad e Nitidez (`v0.6.1` – `v0.6.3`):**
  - Borda de destaque das miniaturas perfeitamente retangular, área de arraste da barra de título integrada, barra lateral reabrível até `718 DIPs`, transições suaves Fluent 2 Mica em `F11`/`F5`, rolagem 2D nativa com touchpad no modo paginado com zoom, margens uniformes de `16 DIPs`, ícones atualizados de **Ajustar à Página** (vertical 90°) / **Ajustar à Largura** (horizontal) e correção de nitidez (`FPDFBitmap_BGRx` + *Unsharp Mask* 3×3 mascarada) e do bug de renderização em `25%` na inicialização.

---

## 📦 Ciclo Beta Atual (`v0.6.4-beta` — Estabilização e Microsoft Store)
- [x] **Versionamento Unificado e Protocolo de Release:**
  - Esquema unificado `0.6.4-beta` (Git / App / Inno Setup) ↔ `0.6.4.0` (Microsoft Store MSIX) em `Directory.Build.props` e protocolo padrão de release notes documentado em `AGENTS.md`.
- [x] **Empacotamento MSIX e Preparo para a Microsoft Store:**
  - Suporte a build dual (`-p:BuildMsix=true` em `WinPDF.csproj`), detecção `PackageIdentityHelper.IsPackaged`, ativação de arquivos `.pdf` empacotada (`ExtendedActivationKind.File`), Jump List empacotada (`Windows.UI.StartScreen.JumpList`), `Package.appxmanifest` com identidade oficial do Partner Center (`Fluentify.WinPDFReader`), script `tools/Package-Msix.ps1`, assets oficiais em `src/WinPDF/Assets/Store/` e novo ícone `pdf-document.ico` para arquivos `.pdf`.
- [x] **Toque: Marca-texto Imediato no Modo "Toque Desenha" e Correção de Segurar-e-Arrastar:**
  - `TouchHighlightDrawOverlay` aplica o marca-texto imediatamente ao arrastar 1 dedo no modo **Marca-texto + Desenhar com toque** (mantendo 2 dedos para pan/zoom) e mantém as alças de seleção visíveis para expandir/reduzir a marcação no lugar (`ReplaceMarkupAnnotationsAsync`, 1 passo no `Ctrl+Z`).
  - Segurar e arrastar no texto agora preserva a âncora exata do caractere inicial e evita encerramento prematuro do arrasto por falhas transitórias de `GetPointerInfo`.
- [x] **Botão/Link do Ko-fi e Pix (Brasil) na Seção "Sobre" (Configurações):**
  - Card discreto Fluent 2 na coluna Sobre com botão monocromático do **Ko-fi** (`https://ko-fi.com/fluentify`) e botão **Apoiar via Pix** exibido exclusivamente quando a região/localidade do sistema for Brasil (`fluentify@outlook.com` com diálogo de cópia rápida).
- [x] **Geração do `.msixbundle` para Microsoft Store (`v0.6.4.0`):**
  - Gerado `artifacts/msix/WinPDF-0.6.4.0.msixbundle` (`x64` + `ARM64` Release sem assinatura via `tools/Package-Msix.ps1 -ForStore`).
- [ ] **Validação no WACK e Publicação Beta na Microsoft Store:**
  - Validar pacote localmente no Windows App Certification Kit (WACK) e enviar `0.6.4.0` no Partner Center com visibilidade por link direto.

---

## 📦 Em Desenvolvimento (`v0.7.0-alpha`): Sistema de Abas, Lado a Lado e Integração com Windows
> Plano detalhado em [`docs/PLAN-0.7.0.md`](docs/PLAN-0.7.0.md).

- [x] **Fase 1 — Fundação Multi-Documento e Desacoplamento de Singletons (`v0.7.0-alpha`):**
  - Escopo de DI por janela (`WindowSession` + `WindowManager`), desestaticização do `PdfPageCanvas` via `PdfCanvasHost`, e modelo de abas (`DocumentTabItem`, `TabHibernationSnapshot`, `Tabs`, `SelectedTab`, `_closedTabsHistory`) no `ShellViewModel` preservando estado independente por aba (`CurrentPageIndex`, `ZoomFactor`, `ViewMode`, `LastVerticalOffset`, `LastHorizontalOffset`, histórico de busca, barra lateral e pilha de Undo/Redo).
- [x] **Fase 2 — Barra de Abas Nativa (`TabView`) e Atalhos (`MainWindow.xaml` — `v0.7.0`):**
  - `TabView` nativo do WinUI 3 integrado ao Mica, visível apenas com > 1 aba, abas de largura igual (`TabWidthMode="Equal"`), indicador de modificação (`•`), indicador de hibernação, fechar com clique do meio, `TabDroppedOutside` (arrastar para nova janela), `Ctrl+T`, `Ctrl+W`/`Ctrl+F4`, `Ctrl+Tab`/`Ctrl+Shift+Tab`, `Ctrl+1..9` e `Ctrl+Shift+T` (reabrir último fechado).
- [x] **Fase 3 — Preferência de Abertura, `SplitButton` Extensível, Restauração de Abas e Single-Instance (`v0.7.0`):**
  - `DefaultOpenBehavior` (Nova aba por padrão, invertível para Nova janela nas Configurações), `SplitButton` no botão Abrir com opção secundária, **Abrir lado a lado…** (placeholder), **Reabrir aba fechada**, e espaço reservado para **Documentos recentes** (integrado na Fase 4).
  - Opção renomeada para *"Reabrir último(s) documento(s) ao iniciar"*, persistindo e restaurando todas as abas abertas (`LastOpenedTabs` / `LastOpenedTabIndex`).
  - Redirecionamento single-instance (`Program.cs` + `AppInstance.FindOrRegisterForKey`) para abrir `.pdf` do Explorer em nova aba/janela.
- [x] **Fase 4 — Tela Inicial com Documentos Recentes (`v0.7.0`):**
  - Tela inicial responsiva (`HomeView`) sobre Mica com cache JPEG em disco (`RecentThumbnailCacheService`, **0 MB** RAM ociosa e proteção contra download de placeholders OneDrive/nuvem), título + localização com ícone de nuvem/rede, botão fechar (`×` / `Esc`) quando há abas abertas, configuração **Mostrar documentos recentes** (`ShowRecentFiles`) e lista dos últimos 10 recentes no dropdown do `SplitButton` **Abrir arquivo**.
- [ ] **Fase 5 — Abrir Lado a Lado (Split View Interno) (`v0.7.0`):**
  - Dois `DocumentView` lado a lado com divisor redimensionável (`SplitterContainer`) na mesma janela, indicador de painel ativo e roteamento de comandos/atalhos.
- [ ] **Fase 6 — Hibernação Automática de Abas Inativas (`v0.7.0`):**
  - Hibernar abas limpas em background (fechando `FPDF_DOCUMENT` e limpando `TileCache`/miniaturas, mantendo `TabHibernationSnapshot` de ~2 KB) para economizar RAM sem escrita em SSD, protegendo abas com alterações não salvas.
- [ ] **Fase 7 — Menu Compartilhar nativo do Windows e Testes (`v0.7.0`):**
  - Menu **Compartilhar** nativo e expansão do `AutoTestRunner` / `RamBenchmarkRunner` cobrindo múltiplas abas, hibernação e lado a lado com zero vazamento de handles nativos.
- [ ] **Formulários (AcroForms), Anexos, Marcadores, Auto-Updater e Testes (`v0.7.1+`):**
  - Exportação de anexos embutidos (`FPDFAttachment_GetFile` em `AttachmentsTabPage.xaml`).
  - Marcadores de usuário persistentes (`%LOCALAPPDATA%\WinPDF\bookmarks.json` em `BookmarksTabPage.xaml`).
  - Preenchimento interativo básico de formulários AcroForms.
  - `UpdateService` via GitHub Releases (para instalações fora da Microsoft Store).
  - Expansão contínua do `AutoTestRunner.cs` (`tools/Run-AutoTest.ps1`) cobrindo múltiplas abas e novos fluxos com zero vazamento de handles nativos.
