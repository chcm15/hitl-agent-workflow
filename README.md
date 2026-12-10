# hitl-agent-workflow

Motor em C# que roda um workflow de agentes de IA etapa por etapa, para nos checkpoints humanos e retoma depois de reiniciar.

Projeto de estudo pessoal, com dados sintéticos.

## Problema

Um agente que redige e publica sozinho erra sem ninguém ver. Pôr uma pessoa no meio resolve, mas cria outro problema: o processo precisa esperar horas por uma decisão, sobreviver a um reinício e não refazer nem duplicar o que já foi feito.

O exemplo prepara um comunicado para os associados de um clube de leitura fictício: pesquisa fatos numa base local, redige, revisa o tom e salva como rascunho. Uma pessoa aprova, pede ajuste com comentário ou rejeita depois da redação e depois da revisão.

## Arquitetura

```mermaid
flowchart LR
    arquivo["workflow.json (etapas, esquemas, aprovação, timeout)"]
    cli["CLI hitl: start, status, approve, adjust, reject, resume"]
    subgraph motor["WorkflowEngine"]
        validador["WorkflowLoader: valida o arquivo"]
        execucao["Executa a próxima etapa pendente"]
        esquema["Confere a saída contra o esquema"]
    end
    agentes["Agentes falsos determinísticos ou LLM opcional"]
    eventos[("SQLite: log de eventos por execução")]
    rascunho["out/rascunhos/execucao.md"]

    arquivo --> validador
    cli --> motor
    execucao -->|"entrada montada das etapas anteriores"| agentes
    agentes --> esquema
    motor -->|"grava eventos"| eventos
    eventos -->|"reconstrói o estado"| motor
    agentes -->|"publicador"| rascunho
```

`src/HitlWorkflow` tem o motor, o log de eventos, a validação e os agentes. `src/HitlWorkflow.Cli` é a linha de comando. O workflow de exemplo e a base de fatos ficam em `exemplos/`.

Cada etapa do arquivo declara `agent`, `input` (referências como `params.tema` ou `steps.redigir.corpo`), `output` (campos obrigatórios, tipos e constante opcional), `requiresApproval`, `timeoutSeconds` e, se quiser LLM, `prompt`.

## Como rodar

Pré-requisito: .NET SDK 10. Sem chave, sem rede, sem Docker. Rode a partir da raiz do repositório.

```bash
dotnet build
dotnet run --project src/HitlWorkflow.Cli -- validate exemplos/comunicado-associados.workflow.json
dotnet run --project src/HitlWorkflow.Cli -- start exemplos/comunicado-associados.workflow.json --param tema=encontro-de-dezembro --run-id demo
dotnet run --project src/HitlWorkflow.Cli -- adjust demo --comment "Lembrar que haverá café."
dotnet run --project src/HitlWorkflow.Cli -- approve demo
dotnet run --project src/HitlWorkflow.Cli -- approve demo --comment "ok"
dotnet run --project src/HitlWorkflow.Cli -- status
```

O `start` para em `redigir` e mostra o texto. O `adjust` refaz só essa etapa com o comentário. O primeiro `approve` roda a revisão de tom e para de novo; o segundo salva `out/rascunhos/demo.md`. Cada comando é um processo novo, então a retomada depois de reiniciar acontece em toda chamada.

Para ver uma falha: `start ... --param tema=feira`. A base não tem fatos sobre esse tema, a etapa `pesquisar` falha e a execução para com o motivo.

Códigos de saída: 0 concluída ou aguardando aprovação, 1 falhou ou rejeitada, 2 erro de uso ou arquivo inválido.

## Configuração

| Opção | Padrão | Para quê |
| --- | --- | --- |
| `--db` | `out/hitl.db` | arquivo SQLite com os eventos |
| `--kb` | `exemplos/base-clube.json` | base local de fatos do pesquisador |
| `--drafts` | `out/rascunhos` | pasta dos rascunhos |
| `--run-id` | gerado | id da execução no `start` |
| `--llm` | desligado | usa um LLM real nas etapas que têm `prompt` |

Com `--llm`, copie `.env.example` para `.env` e preencha `LLM_BASE_URL`, `LLM_API_KEY` e `LLM_MODEL` (API compatível com OpenAI). Esses valores só são lidos nesse modo. As etapas sem `prompt` (pesquisa local e rascunho) continuam locais.

## Decisões

- **Event sourcing simples no SQLite.** O estado de uma execução é o replay dos seus eventos. Isso dá histórico completo de quem decidiu o quê e torna a retomada trivial: qualquer processo lê o log e sabe onde parou.
- **Versão por execução com chave primária (execução, versão).** Dois processos que leram o mesmo estado não gravam os dois; o segundo recebe erro e roda `status` de novo.
- **A definição vai junto no primeiro evento.** Editar o arquivo depois não muda uma execução em andamento.
- **Etapa concluída nunca roda de novo.** O motor pula etapas concluídas ou aprovadas. Se o processo cai no meio de uma etapa, ela não tem evento de conclusão e roda outra vez na retomada; se cai entre a conclusão e o pedido de aprovação, o motor só registra o pedido.
- **Falha para e reporta.** Exceção, timeout ou saída fora do esquema viram `StepFailed` e a execução termina. Não há nova tentativa automática: quem decide é uma pessoa.
- **Timeout com `WaitAsync`.** O token é cancelado e o motor para de esperar mesmo que o agente ignore o cancelamento.
- **Publicação só como rascunho.** O publicador não tem caminho de publicação: grava um arquivo com `status: rascunho`, e o esquema da etapa exige esse valor.
- **Ajuste é refazer a etapa com o comentário.** O comentário vira entrada do agente, e a etapa para no mesmo checkpoint para nova decisão.
- **Validação junta todos os erros.** Campo desconhecido, agente inexistente, referência a etapa futura ou a campo não declarado, tipo inválido e timeout fora da faixa aparecem de uma vez.
- **JSON em vez de YAML.** Sem dependência extra e com o leitor nativo do .NET.

## Testes

`dotnet test` roda 41 testes xUnit v3, sem rede, em cerca de 5 segundos nesta máquina:

- **Checkpoint:** para em `redigir` sem rodar as etapas seguintes; ajuste refaz só a etapa pendente.
- **Retomada:** motores novos sobre o mesmo arquivo SQLite continuam do checkpoint; processo interrompido no meio de uma etapa refaz só essa etapa.
- **Rejeição:** encerra a execução, nada mais roda e não sai rascunho.
- **Falha:** exceção do agente, base sem fatos, timeout e saída fora do esquema param a execução, sem nova tentativa.
- **Idempotência:** `resume` repetido não roda nada; conclusão sem pedido de aprovação é recuperada sem refazer; gravação com versão velha é recusada.
- **Validação do arquivo:** 18 casos de arquivo inválido e o exemplo válido.
- **LLM e CLI:** o agente LLM contra um `HttpMessageHandler` falso e o fluxo completo pela linha de comando.

## Limitações e próximos passos

- Etapas rodam em sequência; não há ramos nem etapas em paralelo.
- Uma falha encerra a execução. Próximo passo: comando para reabrir uma etapa falha por decisão humana.
- Não há autenticação: quem roda o CLI decide. Próximo passo: registrar o autor de cada decisão no evento.
- O esquema de saída cobre só campos obrigatórios, tipos e constante de texto.
- O modo LLM não foi testado contra um provedor real nesta entrega; os testes usam resposta simulada.

## Licença

MIT. Veja [LICENSE](LICENSE).
