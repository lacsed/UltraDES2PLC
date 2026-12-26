# Escudo supervisório para políticas de RL e ST gerado por LLM

Branch `feat/rl-shield`. O escudo é um `FUNCTION_BLOCK` IEC 61131-3 gerado pelo UltraDES2PLC. A cada scan ele recebe a proposta de evento controlável de um agente externo (política de RL ou código ST gerado por LLM), consulta o supervisor e só libera a proposta se ela estiver habilitada. Caso contrário, bloqueia ou usa um fallback habilitado. Eventos não controláveis vêm das entradas e sempre atualizam o estado.

## Design

Semântica de scan:

- No máximo um evento por scan. Não há avalanche: a decisão usa o estado do início do scan e o estado é confirmado uma única vez no fim.
- Eventos não controláveis têm prioridade. Se um deles ocorre, a proposta é adiada (`proposal_deferred`) e isso não conta como intervenção.
- Sensores são tratados por borda de subida e enfileirados em FIFO (capacidade padrão 16). Estouro liga `queue_overflow`. Uma ocorrência que deixou de ser elegível é descartada sem preemptar a proposta.
- Evento compartilhado só é elegível se todas as plantas participantes o habilitarem.

Proposta:

- Modo índice (padrão): `proposal = 0` significa nenhuma proposta; `k >= 1` é o índice 1-based do evento controlável (`ActionIndex`). Índice fora da faixa é inválido e tratado como bloqueado.
- Modo booleano: um BOOL por ação. Se mais de uma vier verdadeira, vale a primeira na ordem de fallback e `multiple_proposals` é ligado.

Intervenção (`ShieldInterventionMode`):

- `Fallback` (padrão): se a proposta for desabilitada ou inválida, libera um evento controlável habilitado, se houver.
- `Block`: não libera comando.

Escolha do fallback (`ShieldFallbackSelection`):

- `LeastRecentlyReleased` (padrão): entre os controláveis habilitados, libera o que foi liberado pelo escudo há mais tempo. Evento nunca liberado vem primeiro; empate segue a ordem de fallback. É a opção de justiça.
- `RoundRobin`: a busca começa no controlável seguinte ao último liberado pelo escudo.
- `FixedPriority`: sempre o primeiro habilitado na ordem de fallback (menor índice, salvo `FallbackPriority`).

O padrão é aging, e não round-robin, porque no cluster tool n=2 o round-robin também deixa de retornar ao estado marcado sob política adversarial (ver medições). Isso não significa que as peças deixem de ser concluídas.

API pública em `PLCprogram`:

- `GenerateShield(ShieldGenerationOptions?)` devolve `ShieldArtifact`.
- `ToShieldStructuredText`, `ToShieldPlcOpenXml`, `ToShieldCodesysXml`.

`ShieldArtifact` traz o ST (bloco + PROGRAM wrapper), PLCopen XML, XML CODESYS, `Events`, `Observations` (variável, autômato, se é planta, rótulos e rótulo inicial), tamanhos e os nomes das portas: `RESET`, `proposal`, `active_ev`, `proposal_blocked`, `proposal_deferred`, `fallback_used`, `intervention_count` (DINT), `invalid_proposal`, `multiple_proposals`, `queue_overflow`, `fired_unc`, além de `enabled_*`, comandos `p_*` e observações `obs_*_state`.

Estimativas de memória usam BOOL = 1, INT = 2 e DINT = 4 bytes. Memória de estado: um INT por autômato rastreado, um BOOL por estado local e a FIFO. Estrutura de decisão: no BDD direto, três tabelas INT incluindo terminais mais o vetor de bits; no explícito, uma referência por estado de desabilitação. As estimativas excluem alinhamento, código executável, E/S, temporários e overhead do FB. Também excluem o controle do fallback: no aging, `fb_clock`, `fb_best`, `fb_chosen` e um `fb_last_*` por controlável; no round-robin, o cursor e os temporários da busca. Somando as variáveis declaradas do FUNCTION_BLOCK, inclusive arranjos e excluindo as instâncias `R_TRIG`, o BDD direto ocupa 264 B no bloqueio e na prioridade fixa, 272 B no round-robin e 290 B no aging, na pequena fábrica; no cluster n=2, 619, 627 e 657 B; no n=3, 1654, 1662 e 1708 B; no n=4, 3721, 3729 e 3791 B; no n=5, 7336, 7344 e 7422 B; no FMS, 5378, 5386 e 5452 B. A coluna "Estado" das tabelas abaixo é só a estimativa parcial.

## Interface com o lado de RL

Os modelos e políticas exportados estão em `/workspace/rl-seds/topico2/interface/` (schema 1.0): `pequena_fabrica`, `fms`, `cluster_tool_n2` … `cluster_tool_n5`, com `<modelo>.json`, `<modelo>_arvore.json`, `index.json` e `README.md`.

- Eventos: `name` e `controllable`.
- Componentes: `role` plant/spec, `states` como rótulos, `initial`, `marked`, transições `[origem, evento, destino]`.
- Supervisor: `state_tuples[i][j]` indexa `components[j].states`.
- Políticas: `prioridade_fixa` (`action` texto ou null) e `gulosa_max_paralelo` (lista). A árvore desce à esquerda quando `left_mask & (1 << v)`.

O harness reconstrói os autômatos nomeados a partir do JSON. Os `.ads` em `ultrades_ads/<modelo>/` carregam com `DeterministicFiniteAutomaton.FromAdsFile`, mas perdem os nomes originais dos eventos; o mapa está em `event_map.json`.

Contrato no CLP, por scan:

1. A política observa a tupla pelos índices `obs_*_state`. `ShieldObservationInfo.StateLabels` converte o índice local do escudo no rótulo do componente, e daí no índice JSON.
2. A política escreve `proposal` com o índice 1-based do evento controlável na ordem dos controláveis (0 = espera).
3. O escudo libera no máximo um evento e publica `active_ev` (id DES, a partir de 1) e os diagnósticos.

Exemplo, pequena fábrica. Controláveis na ordem `a1`, `a2`, `m1`, `m2`, então `proposal` 1 = `a1`, 2 = `a2`, 3 = `m1`, 4 = `m2`. Componentes: M1, M2, B1, BR. A tupla inicial é `[1, 1, 0, 0]` (`M1_I|M2_I|B1_0|BR_0`). Na tabela `prioridade_fixa`, `state_id` 0 tem `action` `a1`, logo a proposta é `1`.

```json
{
  "state_id": 0,
  "tuple": [1, 1, 0, 0],
  "action": "a1",
  "proposal": 1
}
```

O campo `proposal` é a tradução para a porta do escudo; o JSON exportado guarda o nome do evento.

Geração em C#:

```csharp
var shield = program.GenerateShield(new ShieldGenerationOptions
{
    InterventionMode = ShieldInterventionMode.Fallback,
    FallbackSelection = ShieldFallbackSelection.LeastRecentlyReleased
});
File.WriteAllText("RL_SHIELD.st", shield.StructuredText);
```

## Harness

Projeto `UltraDES2PLC.ShieldHarness`, incluído na solução. Simula o ciclo: sensores da planta, proposta, ST gerado do escudo, saídas, e compara com um oráculo (supervisor monolítico do UltraDES e semântica de referência).

```bash
dotnet UltraDES2PLC.ShieldHarness/bin/Release/net8.0/UltraDES2PLC.ShieldHarness.dll \
  /workspace/rl-seds/topico2/interface <saida> <scans> [modelos] [taxa_planta]
```

- `SHIELD_LLM_DIR`: raiz de `runs_v1`; cada `iter_*.st` é executado como política (`c0..` = tupla, saída `req_event`).
- `SHIELD_ENCODINGS`: filtra codificações, por exemplo `bdd-direto`.
- `SHIELD_TRACE=<politica>`: grava `trace.txt`.
- `SHIELD_SEED`: semente base do fluxo aleatório da planta e da política. O padrão é 20261225. A semente efetiva soma o comprimento e o primeiro caractere do nome da política e o modo de intervenção, mas não a escolha do fallback. Por isso fallback-lru, fallback-rr e fallback-fixo compartilham o mesmo fluxo para uma dada política, e o bloqueio usa outro fluxo.

Duas propriedades são medidas separadamente. **Não bloqueio SCT** é o retorno ao estado marcado: de todo estado alcançável deve ser possível chegar a um marcado. **Produção em regime** é a saída contínua de peças, contada pelos eventos de saída: `b2` na pequena fábrica, `1|4` no cluster tool e `64` + `66` no FMS. Uma execução pode produzir peças sem voltar ao marcado.

Ciclo concluído = retorno a um estado marcado do supervisor depois de ter saído do conjunto marcado. Nos seis modelos o único estado marcado é o inicial, em que todos os componentes estão no estado inicial. Portanto a métrica conta retornos ao estado ocioso, não peças concluídas. O harness grava `eventos.csv` com a contagem de cada evento disparado. No cluster tool, `1|4` é a transição do robô 1 do estado 2 de volta ao estado 0, e ela ocorre muitas vezes sem que o supervisor volte à marcação. No FMS, os eventos que entram na marcação são `64` e `66`, e eles também ocorrem fora desse retorno.

Políticas do harness: `adversarial` (propõe sobretudo evento desabilitado, com alguns índices inválidos e esperas), `aleatoria`, `sempre-invalida` (o fallback decide em todo scan em que não há não controlável) e as duas políticas exportadas.

## Resultados medidos

Host: simulador ST em C# no box, não o tempo de um CLP. Os tempos médios variam entre execuções porque o box estava compartilhado; servem como ordem de grandeza.

Em todas as rodadas abaixo: ações proibidas = 0, divergências do oráculo = 0, divergências de máscara = 0, overflow de fila = 0.

### Pequena fábrica

3000 scans, taxa de planta padrão 0,35.

| Codificação | Modo | ST (B) | Estado (B) | Decisão (B) | Ciclos, adversarial | Intervenções, adversarial |
|---|---|---:|---:|---:|---:|---:|
| explícito monolítico | fallback-lru | 15294 | 62 | 38 | 293 | 2100 |
| explícito monolítico | fallback-rr | 15082 | 62 | 38 | 306 | 2097 |
| explícito monolítico | fallback-fixo | 14034 | 62 | 38 | 262 | 2101 |
| explícito monolítico | bloqueio | 13706 | 62 | 38 | 0 | 2778 |
| BDD direto | fallback-lru | 14530 | 56 | 150 | 293 | 2100 |
| BDD direto | fallback-rr | 14318 | 56 | 150 | 306 | 2097 |
| BDD direto | fallback-fixo | 13270 | 56 | 150 | 262 | 2101 |
| BDD direto | bloqueio | 12942 | 56 | 150 | 0 | 2778 |

BDD direto: 22 nós. Políticas exportadas: 0 intervenções; ciclos 311 (`gulosa_max_paralelo`) e 279 (`prioridade_fixa`) com fallback-lru. Na pequena fábrica os três fallbacks concluem ciclos; o bloqueio com política adversarial não conclui nenhum, porque a proposta rejeitada não é substituída.

### Cluster tool, FMS e comparação dos fallbacks

20000 scans, taxa de planta 1,0 (um não controlável elegível é oferecido em todo scan em que a fila permite), codificação BDD direto.

Ciclos concluídos:

| Modelo | Política | fallback-lru | fallback-rr | fallback-fixo | bloqueio |
|---|---|---:|---:|---:|---:|
| cluster_tool_n2 | adversarial | 1372 | 0 | 0 | 0 |
| cluster_tool_n2 | sempre-invalida | 1428 | 0 | 0 | 0 |
| cluster_tool_n2 | aleatoria | 24 | 27 | 0 | 25 |
| cluster_tool_n3 | adversarial | 873 | 0 | 0 | 0 |
| cluster_tool_n3 | sempre-invalida | 909 | 0 | 0 | 0 |
| cluster_tool_n3 | aleatoria | 0 | 0 | 0 | 1 |
| cluster_tool_n4 | adversarial | 640 | 0 | 0 | 0 |
| cluster_tool_n4 | sempre-invalida | 666 | 0 | 0 | 0 |
| cluster_tool_n4 | aleatoria | 1 | 0 | 0 | 0 |
| cluster_tool_n5 | adversarial | 505 | 0 | 0 | 0 |
| cluster_tool_n5 | sempre-invalida | 526 | 0 | 0 | 0 |
| cluster_tool_n5 | aleatoria | 0 | 0 | 0 | 0 |
| fms | adversarial | 869 | 0 | 0 | 0 |
| fms | sempre-invalida | 909 | 0 | 0 | 0 |
| fms | aleatoria | 5 | 3 | 0 | 0 |

Com política adversarial e com proposta sempre inválida, só o aging volta ao estado marcado no cluster tool n=2 a n=5 e no FMS; round-robin, prioridade fixa e bloqueio ficam em 0 ciclos. Isso mede retorno à marcação, não produção. A contagem de eventos muda a leitura. No cluster tool n=2 e n=3, e na seed 1 de n=4 e n=5, round-robin e prioridade fixa disparam `1|4` praticamente tantas vezes quanto o aging, então as peças continuam saindo e o que falta é o retorno ao estado ocioso. No FMS a diferença é de produto: no aging adversarial, `64` ocorre 435 vezes e `66` ocorre 434; no round-robin adversarial, `64` ocorre 1009 vezes e `66` não ocorre; na prioridade fixa adversarial, `64` ocorre 1007 vezes e `66` não ocorre. Round-robin e prioridade fixa mantêm um tipo de peça e deixam de concluir o outro, sem voltar à marcação. O bloqueio adversarial fica parado no estado inicial, com 0 ocorrências desses eventos. Com política aleatória o aging conclui poucos ciclos ou nenhum em n=3, n=4 e n=5; a aleatória às vezes propõe um evento habilitado que desfaz o avanço, e o fallback só age quando a proposta é rejeitada.

As políticas exportadas (`prioridade_fixa` e `gulosa_max_paralelo`) têm 0 intervenções e 0 retornos ao marcado no cluster tool e no FMS. Elas propõem eventos habilitados, então o escudo as aceita e o fallback não decide. Isso não é parada de produção: no n=2, as duas exportadas disparam `1|4` 1428 vezes; no n=3, 908; no n=4, 665; no n=5, 524; no FMS, `64` ocorre 1051 vezes e `66` não ocorre. O escudo garante segurança. Não garante não bloqueio SCT quando a própria política propõe um evento habilitado que mantém um ciclo produtivo fora da marcação.

Taxa de planta 0,35, cluster tool n=2, 20000 scans, BDD direto:

| Política | fallback-lru | fallback-rr | fallback-fixo | bloqueio |
|---|---:|---:|---:|---:|
| adversarial | 1 (scan 21) | 0 | 0 | 0 |
| sempre-invalida | 0 | 0 | 0 | 0 |
| aleatoria | 0 | 0 | 0 | 11 |

Nesse regime os sensores chegam mais devagar e o sistema raramente volta ao estado marcado. O aging adversarial conclui 1 ciclo, contra 0 da prioridade fixa, mas depois do scan 21 não volta a marcar dentro dos 20000 scans. O traço mostra que os eventos continuam ocorrendo. Com proposta sempre inválida, nem o aging volta a marcar. A separação clara entre aging e prioridade fixa aparece com taxa de planta 1,0.

### Tamanhos e tempo de scan

BDD direto, fallback-lru, 20000 scans, taxa 1,0, salvo a pequena fábrica (3000 scans, taxa 0,35).

| Modelo | ST (B) | Estado (B) | Decisão (B) | Nós BDD | Média do scan, adversarial (µs) |
|---|---:|---:|---:|---:|---:|
| pequena_fabrica | 14530 | 56 | 150 | 22 | 18,7 |
| cluster_tool_n2 | 26347 | 72 | 462 | 73 | 59,3 |
| cluster_tool_n3 | 47356 | 92 | 1441 | 235 | 219,2 |
| cluster_tool_n4 | 79109 | 112 | 3452 | 569 | 316,1 |
| cluster_tool_n5 | 127483 | 132 | 7011 | 1161 | 392,4 |
| fms | 99470 | 116 | 5101 | 844 | 277,5 |

Cluster tool n=2, explícito monolítico, fallback-lru: ST 43042 B, estado 104 B, decisão 278 B. Cluster tool n=3, explícito: ST 478996 B. Cluster tool n=4, explícito monolítico, fallback-lru: ST 7186263 B; a simulação explícita de n=4 foi interrompida por tempo, e n=4, n=5 e FMS foram medidos só em BDD direto. Numa geração anterior, o ST explícito do FMS tinha 94674727 B, com XML CODESYS de 101089346 B; essa codificação não foi simulada.

PLCopen XML do BDD direto, fallback-lru: n=4 119857 B, n=5 177411 B, FMS 141533 B.

### Compilação IEC

`matiec` (`iec2c`, fork thiagoralves/matiec) compilou com código 0 todos os ST de escudo da pequena fábrica e do cluster tool n=2 (três codificações, quatro modos) e os ST BDD direto de n=3, n=4, n=5 e FMS (quatro modos). Os 9 ST do laço LLM também compilaram com código 0.

## ST do laço LLM

Arquivos em `/workspace/rl-seds/topico2/llm_loop/runs_v1/`. Cada ST é um FB de política: entradas `c0..` com os estados dos componentes e saída `req_event` (0 = espera, índice controlável a partir de 1). O harness executa esse FB e entrega `req_event` como proposta ao escudo. 20000 scans, taxa de planta 1,0.

| Arquivo | matiec | Propostas bloqueadas pelo escudo | Intervenções | Ciclos concluídos | Leitura |
|---|---|---:|---:|---:|---|
| pequena_fabrica/iter_0.st | ok | 0 | 0 | 3977 | passa e conclui ciclos |
| cluster_tool_n2/iter_0.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 1428 |
| cluster_tool_n2/iter_1.st | ok | 0 | 0 | 1428 | passa e conclui ciclos |
| cluster_tool_n2/iter_2.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 1428 |
| cluster_tool_n2/iter_3.st | ok | 0 | 0 | 1428 | passa e conclui ciclos |
| cluster_tool_n3/iter_0.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 908 |
| cluster_tool_n3/iter_1.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 908 |
| cluster_tool_n3/iter_2.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 908 |
| cluster_tool_n3/iter_3.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação; 1\|4 = 908 |

Nenhum ST do LLM violou o supervisor: nenhuma proposta foi bloqueada e nenhuma ação proibida passou, nas três codificações e nos quatro modos. Como as propostas eram habilitadas, o fallback não interveio, e o resultado de vivacidade é o da própria política.

No relatório do próprio laço, n=2 iter_1 e iter_3 e n=3 iter_2 estão com `liveness_ok` verdadeiro, e n=2 iter_0 e iter_2 e n=3 iter_0, iter_1 e iter_3 com livelock. Para n=2 isso coincide com os ciclos medidos aqui. Para n=3 iter_2, o laço marca vivacidade estrutural, mas a simulação de scan dele registra `marked_visits` = 1, e o nosso harness também mediu 0 ciclos em 20000 scans. Ou seja, a ausência de estados bloqueantes não se traduziu em retorno à marcação nesta execução de scan.

### Acoplamento do ST do LLM

O acoplamento é justo quanto à interface: `c0..` seguem a ordem dos componentes do JSON, convertida pelos rótulos das observações do escudo, e `req_event` usa a mesma numeração 1-based dos controláveis declarada nos comentários dos ST. A proposta 0 é espera e não aciona o fallback. Diferenças de contagem em relação ao verificador do laço vêm do modelo de planta, não de um mapeamento trocado. O verificador v2 avança um evento por passo; o harness apresenta sensores por borda e pode adiar a proposta quando ocorre um não controlável.

### runs_v2

Três ST em `/workspace/rl-seds/topico2/llm_loop/runs_v2/`, 20000 scans, taxa de planta 1,0, BDD direto. Os três compilaram no `matiec` com código 0. Nenhuma proposta foi bloqueada e nenhuma ação proibida passou, nos quatro modos.

| Arquivo | Retornos ao marcado (harness) | Peças concluídas (harness) | Ciclos do verificador v2 | Peças do verificador v2 |
|---|---:|---:|---:|---:|
| pequena_fabrica/iter_0.st | 5345 | `b2` = 1360 | 5333 | `b2` = 1333 |
| cluster_tool_n2/iter_0.st | 1428 | `1\|4` = 1428 | 1428 | `1\|4` = 1428 |
| cluster_tool_n3/iter_0.st | 909 | `1\|4` = 909 | 909 | `1\|4` = 909 |

No cluster, as duas métricas coincidem e batem com o verificador. Na pequena fábrica, retorno ao marcado e `b2` são contagens diferentes, e a diferença 5345 contra 5333 é compatível com a semântica de scan.

### Política Q protegida

As árvores da Q treinada com escudo estão em `rl_metrics_v2.json`. Foram convertidas em tabelas e executadas no harness, 20000 scans, taxa 1,0, cinco seeds de treino, cluster n=2 e n=3.

Em todas as seeds e nos quatro modos, intervenções = 0, propostas bloqueadas = 0, ações proibidas = 0 e retornos ao marcado = 0. As peças concluídas continuam: `1\|4` = 1428 no n=2 e 908 no n=3. O fallback aging não altera esse resultado, porque só substitui proposta rejeitada, e a Q protegida propõe evento habilitado. O sistema fica num ciclo produtivo que não revisita a marcação.

Um modo opcional de justiça forçada, ou um limite de repetição, poderia substituir uma proposta habilitada quando a marcação não é revisitada por muitos scans. Ele preservaria a segurança se a substituição continuar habilitada, mas deixaria de respeitar a política e não garante retorno à marcação sem uma condição de vivacidade. Não foi implementado. O escudo garante segurança. Não garante retorno ao marcado.

### Várias seeds no cluster tool n=2

BDD direto, 20000 scans, taxa 1,0, seeds 1 a 10. Média ± desvio amostral.

| Modo | Política | Retornos ao marcado | Peças `1\|4` |
|---|---|---:|---:|
| fallback-lru | adversarial | 1368,6 ± 1,6 | 1368,6 ± 1,6 |
| fallback-rr | adversarial | 0 ± 0 | 1368,2 ± 1,5 |
| fallback-fixo | adversarial | 0 ± 0 | 1368,2 ± 1,5 |
| bloqueio | adversarial | 0 ± 0 | 0 ± 0 |
| fallback-lru | sempre-invalida | 1428 ± 0 | 1428 ± 0 |
| fallback-rr | sempre-invalida | 0 ± 0 | 1428 ± 0 |
| fallback-fixo | sempre-invalida | 0 ± 0 | 1428 ± 0 |
| fallback-lru | aleatoria | 19,9 ± 8,3 | 1310,5 ± 1,8 |
| fallback-rr | aleatoria | 17,8 ± 4,0 | 1310,5 ± 1,8 |
| fallback-fixo | aleatoria | 0,2 ± 0,4 | 1310,5 ± 1,8 |

Ações proibidas = 0 e divergências do oráculo = 0 em todas essas execuções. A separação entre critérios aparece nos retornos ao marcado, não nas peças. A política adversarial é uma comparação pareada entre fallback-lru, fallback-rr e fallback-fixo, porque a escolha do fallback não entra na semente. Ela não é pareada com o bloqueio, que usa outro fluxo. Como a proposta adversarial depende do conjunto desabilitado, as trajetórias divergem depois que os critérios escolhem eventos diferentes. A proposta sempre inválida é a comparação mais limpa do fallback, porque o fallback decide em todo scan de decisão. Não há vazamento que dê ao aging mais peças por causa da contagem de ciclos: no n=2, as peças dos três fallbacks coincidem, e o aging só se distingue por voltar ao marcado.

### Várias seeds no cluster tool n=3 e no FMS

BDD direto, 20000 scans, taxa 1,0, seeds 1 a 5. Média ± desvio amostral. n=4 e n=5 foram medidos só na seed 1 desta revisão, além da seed padrão já publicada.

| Modelo | Modo | Política | Retornos ao marcado | Peças |
|---|---|---|---:|---:|
| n=3 | fallback-lru | adversarial | 871,2 ± 1,1 | `1\|4` = 871,2 ± 1,1 |
| n=3 | fallback-rr | adversarial | 0 ± 0 | `1\|4` = 870,2 ± 1,1 |
| n=3 | fallback-fixo | adversarial | 0 ± 0 | `1\|4` = 870,4 ± 1,1 |
| n=3 | fallback-lru | sempre-invalida | 909 ± 0 | `1\|4` = 909 ± 0 |
| n=3 | fallback-rr | sempre-invalida | 0 ± 0 | `1\|4` = 908 ± 0 |
| n=3 | fallback-fixo | sempre-invalida | 0 ± 0 | `1\|4` = 908 ± 0 |
| FMS | fallback-lru | adversarial | 869,4 ± 1,3 | 869,4 ± 1,3 (`64` 434,8; `66` 434,6) |
| FMS | fallback-rr | adversarial | 0 ± 0 | 1006,4 ± 2,1 (`64` 1006,4; `66` 0) |
| FMS | fallback-fixo | adversarial | 0 ± 0 | 1005,4 ± 2,2 (`64` 1005,4; `66` 0) |
| FMS | fallback-lru | sempre-invalida | 909 ± 0 | 909 ± 0 (`64` 455; `66` 454) |
| FMS | fallback-rr | sempre-invalida | 0 ± 0 | 1052 ± 0 (`64` 1052; `66` 0) |
| FMS | fallback-fixo | sempre-invalida | 0 ± 0 | 1051 ± 0 (`64` 1051; `66` 0) |

No n=3, como no n=2, os três fallbacks produzem praticamente o mesmo número de peças. No FMS, round-robin e prioridade fixa produzem mais peças no total, mas só do tipo `64`. O aging produz menos peças no total e conclui os dois tipos.

### Comparação com a v3 do lado de RL

A v3 conta peças pelos mesmos eventos de saída: `b2`, `1|4` e `64` + `66`. Os números só são comparáveis quando a política e o modelo de scan também coincidem.

| Caso | Harness, retornos ao marcado | Harness, peças | v3, retornos | v3, peças |
|---|---:|---:|---:|---:|
| n2 v1 iter_0 e iter_2 | 0 | `1\|4` = 1428 | 0 | 1428 |
| n3 v1 iter_0..3 | 0 | `1\|4` = 908 | 0 | 908 |
| n2 v2 iter_0 | 1428 | `1\|4` = 1428 | 1428 | 1428 |
| n3 v2 iter_0 | 909 | `1\|4` = 909 | 909 | 909 |
| pequena fábrica v2 iter_0 | 5345 | `b2` = 1360 | 5335,6 | 1319,2 |
| prioridade fixa exportada, n4 / n5 / FMS | 0 | 665 / 524 / 1051 | 0 | 665 / 524 / 1051 |

Nos ST determinísticos do cluster e nas políticas exportadas, as peças coincidem. Na pequena fábrica v2, o harness conta 5345 retornos e 1360 peças `b2`, contra 5335,6 e 1319,2 na v3. A diferença é pequena e vem do escalonamento dos não controláveis, não da definição de peça.

A Q protegida, no harness de scan com taxa 1,0, tem 0 retornos ao marcado e `1\|4` = 1428 no n=2 e 908 no n=3, nas cinco seeds de treino e nos quatro modos, com 0 intervenções. Na avaliação por eventos da v3, as peças são 1400 e 800. No `scan_check` da v3, com taxa de sensor 0,35, são 703,6 e 390,0. A propriedade qualitativa é a mesma: produção sem retorno ao marcado, e o aging não intervém porque a proposta é habilitada.

No estresse da v3, ε = 0,2, as peças de aging contra prioridade fixa são 412,4 contra 385,0 no n=4, 293,2 contra 238,6 no n=5, e 684,0 contra 771,2 no FMS. No nosso harness, sob política adversarial e taxa 1,0, as peças do cluster ficam praticamente empatadas: n=4, aging 638 e fixo 637; n=5, aging 504 e fixo 503. No FMS adversarial, o fixo produz mais peças no total, 1007 contra 869, mas só `64`; o aging produz 435 de `64` e 434 de `66`. A vantagem do aging em retornos ao marcado não é uma vantagem de produção no cluster sob essa política adversarial. No FMS, o aging é o que conclui os dois tipos de peça.

## Não bloqueio SCT: dreno por prazo

O escudo de segurança não garante o retorno ao estado marcado. Uma política protegida pode propor sempre eventos habilitados que mantêm o sistema produzindo peças sem nunca voltar ao marcado. O modo `ShieldNonblockingMode.DeadlineDrain` acrescenta um **dreno por prazo**, conforme a especificação do lado de RL (`naobloqueio/spec_escudo_st.md`). Ele é desligado por padrão (`ShieldNonblockingMode.None`), e nesse caso o ST gerado é idêntico ao do commit `46f5848`.

### Design

- Opções: `NonblockingMode = DeadlineDrain` e `DrainDeadlineScans = K` (1 a 32767, padrão 50).
- Análise offline em C# (`ShieldDrainAnalysis`): monta o grafo alcançável do laço fechado (supervisores e plantas rastreados), calcula a distância ao marcado, a ação de dreno por distância e o atrator ao marcado num jogo contra os não controláveis, com um rank.
- Ação de dreno por estado: um controlável habilitado que reduz a distância; senão, esperar se algum não controlável reduz a distância; senão, um controlável que não aumenta a distância, ou esperar. `0` = esperar; `i >= 1` = i-ésimo controlável na ordem de `ActionIndex`.
- Por scan: no início, `dr_mode := (dr_prazo >= K) AND NOT marcado`, avaliado no estado do início do scan. Se um não controlável elegível ocorre, ele tem prioridade. Senão, em modo dreno, a ação de dreno substitui a proposta e o fallback; se for esperar, nenhum controlável é liberado. Fora do modo dreno, o escudo age como antes. No fim do scan, `dr_prazo` volta a 0 se o estado é marcado; senão cresce até saturar em K. O prazo conta scans completos fora do marcado, inclusive os ociosos.
- Codificação da ação de dreno: no explícito monolítico, grupos de flags de estado do supervisor (só quando o estado do supervisor identifica o estado do laço fechado); nos demais casos explícitos, conjunção das flags de estado de todos os autômatos rastreados; no BDD direto, um diagrama de decisão multivalorado reduzido (`dr_comp`, `dr_off`, `dr_child`, todos INT), percorrido por um `WHILE`.
- `dr_mode` é saída do FB. `ShieldArtifact` expõe `DrainStateCount`, `DrainMarkedCount`, `DrainAttractorCount`, `DrainMaxRank` e `DrainTable`.
- Se o atrator não cobre todos os estados alcançáveis, ou se algum evento possível durante o dreno não reduz o rank, a geração lança `InvalidOperationException` e nenhum escudo com dreno é gerado. Nos seis modelos o atrator cobre 100% dos estados: 12, 45, 419, 4184, 42964 e 45504 (pequena fábrica, n2 a n5, FMS), com rank máximo 6, 21, 52, 94, 151 e 67.

### Hipóteses da garantia

A revisão independente com o Codex confirmou a descida de rank nos seis modelos e apontou as hipóteses:

1. **Progresso de eventos.** Uma espera por não controlável termina quando o evento ocorre. Não é preciso justiça forte entre rótulos não controláveis nestes modelos, porque todo não controlável possível durante o dreno reduz o rank. Com sensores em pulsos de probabilidade positiva, o retorno é quase certo, mas não há prazo determinístico em scans. Sob progresso de eventos, o retorno ocorre em no máximo K + H eventos, com H o rank máximo.
2. **Saída do marcado.** O dreno só age fora do marcado. Se o sistema fica parado no marcado, por exemplo no modo bloqueio com política adversarial ou sempre inválida, que nunca sai do estado inicial, não há retorno porque não houve saída. Nas 6600 execuções da varredura, as únicas execuções com dreno e zero retornos (288) são desse tipo: modo bloqueio, políticas adversarial ou sempre inválida, um único estado visitado.
3. **Certificado por supervisor.** Para um supervisor novo é preciso recalcular o atrator e a descida de rank. Se o atrator não cobrir tudo, a geração é recusada.
4. **Sincronização planta/ST** e ausência de RESET permanente.

Correções feitas após a revisão: a busca do grafo passou a identificar estados pela tupla de índices locais (a chave textual podia fundir componentes homônimos, e o estado inicial era inserido duas vezes); a consulta por flags do supervisor e a marcação do supervisor só são usadas quando o estado do supervisor identifica o estado do laço fechado (um supervisor reduzido único podia receber a ação errada); `dr_comp` passou de BYTE para INT, porque o matiec rejeita `CASE` sobre BYTE; a contagem de bytes extras passou a considerar só declarações.

Limites conhecidos, não corrigidos: no explícito monolítico, o índice de estado é INT de 16 bits, e n5 (42964 estados) e FMS (45504) passam de 32767; isso é anterior ao dreno e não afeta o BDD direto usado na varredura. A coluna `intervencoes` conta só rejeições por segurança, não as substituições feitas pelo dreno. `geracao_ms` acumula o tempo desde o início do processo. A FIFO do ST descarta uma entrada obsoleta por scan, enquanto o protótipo Python procura a próxima elegível.

### Resultados

Varredura de 20000 scans, K em {0 (desligado), 10, 50, 200, 500}, seeds 1 a 5 (n4 e n5: seeds 1 a 3), taxa de planta 0,35. Média ± desvio padrão amostral entre seeds. Peças = eventos de saída (`b2`; `1|4`; `64` e `66` separados no FMS). Retornos = `ciclos_concluidos`, isto é, reentradas no marcado. Perda (%) = 100 × (peças com K=0 − peças com K) / peças com K=0, por seed, depois promediada; negativa é ganho. As codificações explícita monolítica e BDD direto deram peças e retornos idênticos em todas as 440 comparações da pequena fábrica e do n2. Nenhuma ação proibida e nenhuma divergência do oráculo ou da máscara nas 6600 execuções.

Resumo do modo padrão (fallback aging, BDD direto):

| Modelo | Política | Peças K=0 | Peças K=500 | Retornos K=0 | Retornos K=500 | Perda K=500 (%) |
|---|---|---|---|---|---|---|
| pequena_fabrica | adversarial | 813,4±11,2 | 813,4±11,2 | 2033,8±58,1 | 2033,8±58,1 | 0,0±0,0 |
| cluster_tool_n2 | adversarial | 794,6±8,9 | 792,4±11,8 | 0,0±0,0 | 39,4±0,5 | 0,3±0,5 |
| cluster_tool_n2 | Q protegida 0 | 740,6±3,8 | 741,6±3,8 | 0,0±0,0 | 37,8±0,4 | −0,1±0,0 |
| cluster_tool_n2 | LLM runs_v2 | 739,6±7,1 | 739,6±7,1 | 739,6±7,1 | 739,6±7,1 | 0,0±0,0 |
| cluster_tool_n3 | adversarial | 549,8±7,4 | 543,2±8,8 | 0,0±0,0 | 35,0±0,0 | 1,2±0,3 |
| cluster_tool_n3 | Q protegida 0 | 477,0±3,2 | 482,2±3,5 | 0,0±0,0 | 35,0±0,0 | −1,1±0,2 |
| cluster_tool_n3 | LLM runs_v2 | 470,4±4,5 | 470,4±4,5 | 470,4±4,5 | 470,4±4,5 | 0,0±0,0 |
| cluster_tool_n4 | adversarial | 422,3±4,9 | 412,3±4,9 | 0,0±0,0 | 32,0±0,0 | 2,4±0,0 |
| cluster_tool_n5 | adversarial | 341,3±3,5 | 333,7±3,8 | 0,0±0,0 | 30,0±0,0 | 2,2±0,3 |
| fms | adversarial | 571,2±8,8 (64: 285,8±4,5; 66: 285,4±4,3) | 579,8±8,3 (64: 301,8±5,5; 66: 278,0±4,1) | 0,0±0,0 | 35,8±0,4 | −1,5±0,3 |
| fms | exportada prioridade_fixa | 688,2±5,8 (64: 688,2±5,8; 66: 0,0±0,0) | 685,4±5,4 (64: 685,4±5,4; 66: 0,0±0,0) | 0,0±0,0 | 36,0±0,0 | 0,4±0,4 |

Leitura: nos clusters e no FMS, sem dreno, as políticas adversarial, aleatória, exportadas e Q protegida produzem peças com zero retornos; com dreno há retornos para todo K de 10 a 500, e os retornos caem quando K cresce. O LLM runs_v2 já voltava ao marcado sozinho no n2 e no n3. A pequena fábrica já voltava ao marcado sem dreno. Com K=500, a perda de produção no modo padrão, considerando todas as políticas, ficou entre −1,7% (FMS, sempre inválida) e 2,5% (n5, sempre inválida). Com K=10 a perda chega a 19,4% (n5, sempre inválida). No FMS, a prioridade fixa e a gulosa exportadas produzem só o tipo 64, com ou sem dreno; o dreno traz o retorno ao marcado, mas não muda essa mistura.

Bytes extras declarados no FB pelo dreno (BOOL=1, INT=2), recalculados com o contador corrigido:

| Modelo | BDD direto | Explícito monolítico |
|---|---:|---:|
| pequena_fabrica | 54 | 7 |
| cluster_tool_n2 | 128 | 7 |
| cluster_tool_n3 | 962 | 7 |
| cluster_tool_n4 | 5208 | 7 |
| cluster_tool_n5 | 24206 | não medido |
| fms | 15666 | não medido |

Esses bytes não incluem a tabela de transição, que já existe no escudo. O protótipo Python informa T + estrutura da ação de dreno: 109, 358, 1244, 3960, 16199 e 8304 B. Os critérios são diferentes, então os valores não são comparáveis diretamente; no BDD direto, o diagrama gerado aqui é maior que a estrutura do Python no n4, n5 e FMS.

Tempo médio de scan no host (simulador ST em C#, com execuções concorrentes na mesma máquina; serve só como ordem de grandeza). No modo padrão, K=0 → K=500: pequena fábrica 18,1 → 19,0 µs (adversarial); n2 44,8 → 45,4 µs; n3 127,1 → 102,6 µs; n4 203,9 → 209,3 µs; n5 353,3 → 483,5 µs; FMS 255,4 → 262,0 µs. O n3 com K=0 teve p99 de 602 µs, então essa diferença não deve ser lida como ganho do dreno.

Compilação no matiec (`iec2c`): com o dreno ligado (K=500, fallback aging), código 0 para a pequena fábrica (explícito monolítico e BDD direto), n2 (explícito monolítico e BDD direto), n3, n4, n5 e FMS (BDD direto). Antes da troca de `dr_comp` para INT, o matiec rejeitava o BDD direto com "'CASE' quantity not an integer or enumerated".

### Comparação com o protótipo Python

O Python usa a Q protegida no n2 e no n3 e uma política exploratória ε=0,2 no n4, n5 e FMS, com outro modelo de sensores (sorteio por não controlável elegível). Os retornos com K=500 são próximos: n2 37,2 no Python contra 37,8 aqui (Q protegida 0); n3 35,4 contra 35,0; n4 33,0 contra 32,0 (adversarial); n5 31,0 contra 30,0; FMS 36,0 contra 35,8. As peças absolutas diferem (pequena fábrica 1446,6 no Python contra 763,6 aqui com Q protegida), o que é coerente com modelos de sensores e políticas diferentes. A perda com K=500 no Python ficou entre −2,2% e 5,5%; aqui, no modo padrão e em todas as políticas, entre −1,7% e 2,5%. A conclusão qualitativa é a mesma: o dreno recupera os retornos ao marcado em todos os modelos e K, sem violação de segurança.

### Tabelas completas

Média ± desvio padrão entre seeds. "NA" indica perda indefinida porque K=0 não produziu peças.

#### Modo fallback-lru, BDD direto

| Modelo | Política | n | Peças K=0 | Peças K=500 | Retornos K=0 | Retornos K=500 | Retornos K=10 / 50 / 200 | Perda K=10 / 50 / 200 / 500 (%) | Proibidas | Intervenções K=0 → K=500 | Scan médio K=0 → K=500 (µs) |
|---|---|---:|---|---|---|---|---|---|---:|---|---|
| pequena_fabrica | adversarial | 5 | 813.4±11.2 | 813.4±11.2 | 2033.8±58.1 | 2033.8±58.1 | 2374.6±29.8 / 2038.0±59.1 / 2033.8±58.1 | 3.0±1.2 / 0.1±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 13972.4±51.7 → 13972.4±51.7 | 18.1 → 19.0 |
| pequena_fabrica | aleatoria | 5 | 779.6±37.5 | 779.6±37.5 | 1960.4±60.9 | 1960.4±60.9 | 2297.0±30.6 / 1968.0±57.2 / 1960.4±60.9 | 1.8±1.5 / 0.1±0.3 / 0.0±0.0 / 0.0±0.0 | 0 | 11147.2±51.6 → 11147.2±51.6 | 18.0 → 20.4 |
| pequena_fabrica | exportada gulosa_max_paralelo | 5 | 825.8±17.0 | 825.8±17.0 | 1803.4±29.5 | 1803.4±29.5 | 2248.6±28.6 / 1810.8±30.2 / 1803.4±29.5 | 2.9±0.4 / 0.1±0.4 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.9 → 18.9 |
| pequena_fabrica | exportada prioridade_fixa | 5 | 829.6±19.8 | 829.6±19.8 | 1802.2±36.9 | 1802.2±36.9 | 2258.0±25.8 / 1814.0±38.2 / 1802.2±36.9 | 2.0±1.4 / 0.2±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.1 → 18.7 |
| pequena_fabrica | Q protegida 0 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.9 → 18.5 |
| pequena_fabrica | Q protegida 1 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.9 → 19.7 |
| pequena_fabrica | Q protegida 2 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.2 → 18.9 |
| pequena_fabrica | Q protegida 3 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.8 → 19.3 |
| pequena_fabrica | Q protegida 4 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.4 → 19.0 |
| pequena_fabrica | LLM runs_v2 | 5 | 774.6±15.2 | 774.6±15.2 | 3054.2±44.4 | 3054.2±44.4 | 3054.2±44.4 / 3054.2±44.4 / 3054.2±44.4 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 19.3 → 19.0 |
| pequena_fabrica | sempre-invalida | 5 | 822.4±24.3 | 822.4±24.3 | 2028.6±31.4 | 2028.6±31.4 | 2381.2±22.1 / 2037.0±33.6 / 2028.6±31.4 | 2.4±1.7 / -0.0±0.1 / 0.0±0.0 / 0.0±0.0 | 0 | 15037.2±46.3 → 15037.2±46.3 | 19.0 → 20.0 |
| cluster_tool_n2 | adversarial | 5 | 794.6±8.9 | 792.4±11.8 | 0.0±0.0 | 39.4±0.5 | 655.4±15.7 / 269.6±2.9 / 92.4±2.1 | 6.7±0.5 / 2.3±0.5 / 0.7±0.3 / 0.3±0.5 | 0 | 13275.2±75.5 → 12644.4±93.0 | 44.8 → 45.4 |
| cluster_tool_n2 | aleatoria | 5 | 781.6±10.1 | 780.0±10.2 | 0.0±0.0 | 39.0±1.0 | 650.0±9.7 / 264.6±3.0 / 90.8±1.5 | 5.5±0.9 / 1.5±0.8 / 0.4±0.6 / 0.2±0.1 | 0 | 11331.6±57.8 → 10793.8±44.2 | 44.4 → 44.5 |
| cluster_tool_n2 | exportada gulosa_max_paralelo | 5 | 798.8±6.6 | 795.0±5.6 | 0.0±0.0 | 37.0±0.0 | 559.0±5.6 / 256.6±2.1 / 86.8±0.4 | 5.8±0.4 / 2.8±0.4 / 0.7±0.5 / 0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 42.6 → 47.1 |
| cluster_tool_n2 | exportada prioridade_fixa | 5 | 796.6±6.2 | 792.8±6.2 | 0.0±0.0 | 37.4±0.5 | 563.8±10.9 / 256.6±1.9 / 87.4±0.5 | 5.6±0.2 / 2.6±0.2 / 1.0±0.3 / 0.5±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 42.9 → 44.9 |
| cluster_tool_n2 | Q protegida 0 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 45.5 → 46.0 |
| cluster_tool_n2 | Q protegida 1 | 5 | 757.4±5.8 | 757.4±5.7 | 0.0±0.0 | 37.2±0.4 | 631.8±14.5 / 256.6±2.1 / 87.8±0.4 | 0.7±0.4 / 0.2±0.3 / -0.0±0.2 / -0.0±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 45.7 → 45.3 |
| cluster_tool_n2 | Q protegida 2 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 46.2 → 44.9 |
| cluster_tool_n2 | Q protegida 3 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 46.0 → 46.2 |
| cluster_tool_n2 | Q protegida 4 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 45.8 → 50.4 |
| cluster_tool_n2 | LLM runs_v2 | 5 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 / 739.6±7.1 / 739.6±7.1 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.8 → 45.1 |
| cluster_tool_n2 | sempre-invalida | 5 | 811.4±5.6 | 807.8±6.1 | 0.0±0.0 | 39.4±1.5 | 646.6±6.8 / 270.2±5.4 / 90.6±0.5 | 7.7±0.7 / 3.0±0.4 / 0.9±0.3 / 0.4±0.2 | 0 | 14314.0±37.8 → 13646.2±16.9 | 43.8 → 46.6 |
| cluster_tool_n3 | adversarial | 5 | 549.8±7.4 | 543.2±8.8 | 0.0±0.0 | 35.0±0.0 | 423.0±5.2 / 180.8±0.8 / 76.0±0.7 | 13.5±0.6 / 5.6±0.7 / 2.3±0.4 / 1.2±0.3 | 0 | 12825.0±73.7 → 11504.4±104.4 | 127.1 → 102.6 |
| cluster_tool_n3 | aleatoria | 5 | 543.6±5.5 | 540.8±4.5 | 0.0±0.0 | 35.0±0.0 | 419.2±6.2 / 179.0±2.9 / 76.4±0.5 | 12.3±0.6 / 4.5±0.6 / 1.5±0.3 / 0.5±0.4 | 0 | 11017.6±52.2 → 9852.8±149.3 | 98.3 → 104.7 |
| cluster_tool_n3 | exportada gulosa_max_paralelo | 5 | 550.2±4.0 | 544.2±3.4 | 0.0±0.0 | 35.0±0.0 | 364.8±7.5 / 173.6±1.1 / 75.0±0.0 | 11.2±0.5 / 5.3±0.4 / 2.2±0.4 / 1.1±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 97.9 → 99.6 |
| cluster_tool_n3 | exportada prioridade_fixa | 5 | 550.0±4.4 | 542.0±5.0 | 0.0±0.0 | 35.0±0.0 | 364.6±6.2 / 173.0±2.1 / 75.2±0.4 | 11.3±0.8 / 5.5±0.5 / 2.4±0.3 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 98.6 → 101.2 |
| cluster_tool_n3 | Q protegida 0 | 5 | 477.0±3.2 | 482.2±3.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 168.4±0.9 / 74.6±0.5 | -2.6±0.4 / -5.3±0.3 / -2.4±0.2 / -1.1±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 100.3 → 103.5 |
| cluster_tool_n3 | Q protegida 1 | 5 | 471.4±2.5 | 473.6±1.5 | 0.0±0.0 | 36.0±0.0 | 360.0±6.3 / 207.2±2.9 / 79.8±0.4 | -3.9±0.4 / -2.5±0.4 / -1.2±0.2 / -0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 95.7 → 101.1 |
| cluster_tool_n3 | Q protegida 2 | 5 | 470.6±2.4 | 474.8±2.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 166.6±1.1 / 74.8±0.4 | -4.0±0.4 / -5.2±0.4 / -2.0±0.3 / -0.9±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 101.2 → 105.9 |
| cluster_tool_n3 | Q protegida 3 | 5 | 477.4±3.0 | 481.2±4.7 | 0.0±0.0 | 35.0±0.0 | 452.4±3.2 / 166.8±1.6 / 74.6±0.5 | 0.6±0.2 / -4.1±0.3 / -1.7±0.2 / -0.8±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 98.2 → 104.0 |
| cluster_tool_n3 | Q protegida 4 | 5 | 486.4±3.0 | 488.6±4.5 | 0.0±0.0 | 35.0±0.0 | 359.6±5.3 / 166.2±1.3 / 74.6±0.5 | -0.6±0.6 / -2.3±0.7 / -1.0±0.4 / -0.5±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 97.7 → 103.5 |
| cluster_tool_n3 | LLM runs_v2 | 5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 / 470.4±4.5 / 470.4±4.5 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 97.7 → 95.2 |
| cluster_tool_n3 | sempre-invalida | 5 | 559.4±5.7 | 554.2±4.0 | 0.0±0.0 | 35.0±0.0 | 416.2±2.9 / 180.4±2.5 / 76.0±0.7 | 14.2±0.7 / 5.9±0.5 / 2.2±0.6 / 0.9±0.5 | 0 | 13834.0±59.3 → 12313.4±51.9 | 100.5 → 100.8 |
| cluster_tool_n4 | adversarial | 3 | 422.3±4.9 | 412.3±4.9 | 0.0±0.0 | 32.0±0.0 | 306.7±1.5 / 134.0±1.0 / 64.3±0.6 | 17.0±0.7 / 8.2±0.6 / 3.8±0.4 / 2.4±0.0 | 0 | 12542.3±79.1 → 10365.0±83.5 | 203.9 → 209.3 |
| cluster_tool_n4 | aleatoria | 3 | 419.3±5.8 | 413.7±3.1 | 0.0±0.0 | 32.7±0.6 | 314.3±1.2 / 135.0±1.7 / 64.7±0.6 | 16.0±0.4 / 6.6±0.3 / 2.5±0.7 / 1.3±0.7 | 0 | 10837.3±83.6 → 9051.3±68.4 | 188.7 → 209.0 |
| cluster_tool_n4 | exportada gulosa_max_paralelo | 3 | 423.3±3.2 | 417.0±1.7 | 0.0±0.0 | 32.0±0.0 | 268.0±2.0 / 113.3±1.2 / 63.3±0.6 | 14.2±0.6 / 6.1±0.6 / 3.5±0.6 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 186.9 → 209.7 |
| cluster_tool_n4 | exportada prioridade_fixa | 3 | 420.0±3.6 | 412.7±4.0 | 0.0±0.0 | 32.0±0.0 | 271.3±8.1 / 112.7±1.5 / 63.7±0.6 | 14.6±0.2 / 6.6±0.4 / 3.1±0.2 / 1.7±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 187.8 → 207.6 |
| cluster_tool_n4 | sempre-invalida | 3 | 429.7±2.5 | 422.0±4.0 | 0.0±0.0 | 32.3±0.6 | 301.0±1.0 / 133.3±3.2 / 64.3±0.6 | 17.8±0.5 / 8.2±0.3 / 3.5±0.4 / 1.8±0.4 | 0 | 13531.7±39.2 → 11207.7±45.5 | 189.2 → 214.7 |
| cluster_tool_n5 | adversarial | 3 | 341.3±3.5 | 333.7±3.8 | 0.0±0.0 | 30.0±0.0 | 244.3±3.8 / 105.0±1.0 / 54.7±0.6 | 18.7±0.9 / 8.2±0.8 / 4.3±0.6 / 2.2±0.3 | 0 | 12402.0±66.5 → 9392.3±53.5 | 353.3 → 483.5 |
| cluster_tool_n5 | aleatoria | 3 | 340.0±4.6 | 333.7±5.0 | 0.0±0.0 | 29.7±0.6 | 250.7±3.5 / 108.7±2.1 / 54.7±0.6 | 18.1±0.7 / 7.2±0.2 / 3.2±0.3 / 1.9±0.2 | 0 | 10780.7±81.5 → 8241.3±75.6 | 346.7 → 472.8 |
| cluster_tool_n5 | exportada gulosa_max_paralelo | 3 | 343.7±1.2 | 335.7±1.5 | 0.0±0.0 | 29.0±0.0 | 214.3±2.1 / 90.7±1.2 / 53.3±0.6 | 15.9±0.4 / 6.2±0.3 / 4.3±0.4 / 2.3±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 347.9 → 474.6 |
| cluster_tool_n5 | exportada prioridade_fixa | 3 | 341.3±3.1 | 333.7±4.0 | 0.0±0.0 | 29.3±0.6 | 216.3±4.5 / 91.0±1.0 / 53.0±0.0 | 16.7±0.5 / 7.2±0.7 / 4.6±0.6 / 2.2±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 349.3 → 480.9 |
| cluster_tool_n5 | sempre-invalida | 3 | 346.7±4.0 | 338.0±3.5 | 0.0±0.0 | 29.3±0.6 | 239.7±5.1 / 105.7±1.2 / 54.7±0.6 | 19.4±0.5 / 8.5±0.8 / 4.2±0.8 / 2.5±0.4 | 0 | 13370.0±73.0 → 10133.3±93.5 | 351.6 → 469.1 |
| fms | adversarial | 5 | 571.2±8.8 (64: 285.8±4.5; 66: 285.4±4.3) | 579.8±8.3 (64: 301.8±5.5; 66: 278.0±4.1) | 0.0±0.0 | 35.8±0.4 | 352.2±5.3 / 204.2±2.3 / 79.4±0.5 | -10.2±1.0 / -4.6±0.3 / -2.5±0.5 / -1.5±0.3 | 0 | 12872.0±74.3 → 11638.2±115.4 | 255.4 → 262.0 |
| fms | aleatoria | 5 | 568.6±2.3 (64: 282.0±1.4; 66: 286.6±2.3) | 573.8±2.4 (64: 294.0±3.8; 66: 279.8±3.1) | 0.0±0.0 | 35.0±0.0 | 357.4±4.7 / 203.8±2.6 / 78.8±0.4 | -11.1±0.6 / -4.6±0.3 / -2.4±0.4 / -0.9±0.4 | 0 | 11018.2±74.5 → 9832.2±99.9 | 232.7 → 269.0 |
| fms | exportada gulosa_max_paralelo | 5 | 692.0±6.7 (64: 692.0±6.7; 66: 0.0±0.0) | 688.0±6.5 (64: 688.0±6.5; 66: 0.0±0.0) | 0.0±0.0 | 35.8±0.4 | 340.8±1.6 / 203.6±0.9 / 79.6±0.5 | 5.1±0.5 / 3.4±0.6 / 1.3±0.5 / 0.6±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 226.9 → 274.4 |
| fms | exportada prioridade_fixa | 5 | 688.2±5.8 (64: 688.2±5.8; 66: 0.0±0.0) | 685.4±5.4 (64: 685.4±5.4; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 340.8±1.3 / 202.4±1.5 / 79.8±0.8 | 4.9±0.5 / 2.9±0.3 / 0.8±0.2 / 0.4±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 224.8 → 270.7 |
| fms | sempre-invalida | 5 | 581.4±4.0 (64: 290.8±1.9; 66: 290.6±2.1) | 591.2±3.1 (64: 307.6±1.5; 66: 283.6±2.4) | 0.0±0.0 | 36.0±0.0 | 346.0±2.9 / 206.0±0.7 / 79.4±0.5 | -8.9±1.2 / -4.4±0.9 / -2.4±0.9 / -1.7±0.7 | 0 | 13878.0±40.4 → 12534.4±73.1 | 236.5 → 283.6 |

#### Modo fallback-rr, BDD direto

| Modelo | Política | n | Peças K=0 | Peças K=500 | Retornos K=0 | Retornos K=500 | Retornos K=10 / 50 / 200 | Perda K=10 / 50 / 200 / 500 (%) | Proibidas | Intervenções K=0 → K=500 | Scan médio K=0 → K=500 (µs) |
|---|---|---:|---|---|---|---|---|---|---:|---|---|
| pequena_fabrica | adversarial | 5 | 810.0±11.1 | 810.0±11.1 | 2089.8±56.0 | 2089.8±56.0 | 2375.2±29.8 / 2092.2±56.3 / 2089.8±56.0 | 2.7±1.4 / 0.1±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 13978.8±46.3 → 13978.8±46.3 | 19.6 → 20.2 |
| pequena_fabrica | aleatoria | 5 | 779.2±38.2 | 779.2±38.2 | 1990.6±62.0 | 1990.6±62.0 | 2297.2±30.2 / 1995.4±59.4 / 1990.6±62.0 | 1.8±1.7 / 0.2±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 11157.0±49.3 → 11157.0±49.3 | 18.9 → 19.4 |
| pequena_fabrica | exportada gulosa_max_paralelo | 5 | 825.8±17.0 | 825.8±17.0 | 1803.4±29.5 | 1803.4±29.5 | 2248.6±28.6 / 1810.8±30.2 / 1803.4±29.5 | 2.9±0.4 / 0.1±0.4 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.2 → 18.4 |
| pequena_fabrica | exportada prioridade_fixa | 5 | 829.6±19.8 | 829.6±19.8 | 1802.2±36.9 | 1802.2±36.9 | 2258.0±25.8 / 1814.0±38.2 / 1802.2±36.9 | 2.0±1.4 / 0.2±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.9 → 18.3 |
| pequena_fabrica | Q protegida 0 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.5 → 18.6 |
| pequena_fabrica | Q protegida 1 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.5 → 19.1 |
| pequena_fabrica | Q protegida 2 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.7 → 18.2 |
| pequena_fabrica | Q protegida 3 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.1 → 18.6 |
| pequena_fabrica | Q protegida 4 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.7 → 18.2 |
| pequena_fabrica | LLM runs_v2 | 5 | 774.6±15.2 | 774.6±15.2 | 3054.2±44.4 | 3054.2±44.4 | 3054.2±44.4 / 3054.2±44.4 / 3054.2±44.4 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.1 → 18.7 |
| pequena_fabrica | sempre-invalida | 5 | 820.0±23.2 | 820.0±23.2 | 2083.0±27.2 | 2083.0±27.2 | 2383.8±21.0 / 2086.0±27.0 / 2083.0±27.2 | 2.1±1.7 / -0.0±0.1 / 0.0±0.0 / 0.0±0.0 | 0 | 15048.8±46.4 → 15048.8±46.4 | 19.4 → 20.0 |
| cluster_tool_n2 | adversarial | 5 | 795.0±9.4 | 790.4±8.6 | 0.0±0.0 | 37.6±0.5 | 655.4±15.7 / 262.0±1.2 / 88.2±0.4 | 6.7±0.4 / 2.5±0.5 / 0.9±0.3 / 0.6±0.1 | 0 | 13275.2±63.4 → 12667.8±38.9 | 46.5 → 46.8 |
| cluster_tool_n2 | aleatoria | 5 | 783.2±8.9 | 781.2±8.9 | 0.4±0.9 | 37.8±0.4 | 650.0±9.7 / 261.0±2.7 / 88.2±1.1 | 5.7±0.7 / 2.0±0.4 / 0.7±0.4 / 0.3±0.2 | 0 | 11307.4±41.8 → 10780.0±68.4 | 47.2 → 45.3 |
| cluster_tool_n2 | exportada gulosa_max_paralelo | 5 | 798.8±6.6 | 795.0±5.6 | 0.0±0.0 | 37.0±0.0 | 559.0±5.6 / 256.6±2.1 / 86.8±0.4 | 5.8±0.4 / 2.8±0.4 / 0.7±0.5 / 0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 42.7 → 43.1 |
| cluster_tool_n2 | exportada prioridade_fixa | 5 | 796.6±6.2 | 792.8±6.2 | 0.0±0.0 | 37.4±0.5 | 563.8±10.9 / 256.6±1.9 / 87.4±0.5 | 5.6±0.2 / 2.6±0.2 / 1.0±0.3 / 0.5±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 44.3 → 43.9 |
| cluster_tool_n2 | Q protegida 0 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.6 → 44.7 |
| cluster_tool_n2 | Q protegida 1 | 5 | 757.4±5.8 | 757.4±5.7 | 0.0±0.0 | 37.2±0.4 | 631.8±14.5 / 256.6±2.1 / 87.8±0.4 | 0.7±0.4 / 0.2±0.3 / -0.0±0.2 / -0.0±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 42.4 → 45.2 |
| cluster_tool_n2 | Q protegida 2 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.1 → 44.5 |
| cluster_tool_n2 | Q protegida 3 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 45.8 → 44.5 |
| cluster_tool_n2 | Q protegida 4 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.4 → 45.9 |
| cluster_tool_n2 | LLM runs_v2 | 5 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 / 739.6±7.1 / 739.6±7.1 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.4 → 43.9 |
| cluster_tool_n2 | sempre-invalida | 5 | 810.8±5.5 | 806.0±4.0 | 0.0±0.0 | 37.4±0.5 | 646.6±6.8 / 263.4±3.0 / 87.8±0.4 | 7.6±0.7 / 3.2±0.4 / 1.1±0.6 / 0.6±0.4 | 0 | 14319.8±36.8 → 13636.8±62.6 | 45.6 → 47.6 |
| cluster_tool_n3 | adversarial | 5 | 547.6±7.9 | 540.6±7.1 | 0.0±0.0 | 35.0±0.0 | 423.0±5.2 / 175.4±2.1 / 76.8±0.4 | 13.1±0.5 / 5.5±0.2 / 2.2±0.3 / 1.3±0.3 | 0 | 12846.4±74.6 → 11514.2±105.7 | 100.0 → 103.2 |
| cluster_tool_n3 | aleatoria | 5 | 543.0±6.3 | 537.8±5.6 | 0.0±0.0 | 35.0±0.0 | 419.2±6.2 / 175.0±0.7 / 77.0±0.7 | 12.2±0.7 / 4.6±0.4 / 1.9±0.2 / 1.0±0.5 | 0 | 11034.4±102.1 → 9933.4±101.5 | 99.6 → 102.4 |
| cluster_tool_n3 | exportada gulosa_max_paralelo | 5 | 550.2±4.0 | 544.2±3.4 | 0.0±0.0 | 35.0±0.0 | 364.8±7.5 / 173.6±1.1 / 75.0±0.0 | 11.2±0.5 / 5.3±0.4 / 2.2±0.4 / 1.1±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 96.7 → 101.4 |
| cluster_tool_n3 | exportada prioridade_fixa | 5 | 550.0±4.4 | 542.0±5.0 | 0.0±0.0 | 35.0±0.0 | 364.6±6.2 / 173.0±2.1 / 75.2±0.4 | 11.3±0.8 / 5.5±0.5 / 2.4±0.3 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 96.7 → 99.6 |
| cluster_tool_n3 | Q protegida 0 | 5 | 477.0±3.2 | 482.2±3.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 168.4±0.9 / 74.6±0.5 | -2.6±0.4 / -5.3±0.3 / -2.4±0.2 / -1.1±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 96.2 → 102.3 |
| cluster_tool_n3 | Q protegida 1 | 5 | 471.4±2.5 | 473.6±1.5 | 0.0±0.0 | 36.0±0.0 | 360.0±6.3 / 207.2±2.9 / 79.8±0.4 | -3.9±0.4 / -2.5±0.4 / -1.2±0.2 / -0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 98.2 → 99.8 |
| cluster_tool_n3 | Q protegida 2 | 5 | 470.6±2.4 | 474.8±2.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 166.6±1.1 / 74.8±0.4 | -4.0±0.4 / -5.2±0.4 / -2.0±0.3 / -0.9±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 96.8 → 102.2 |
| cluster_tool_n3 | Q protegida 3 | 5 | 477.4±3.0 | 481.2±4.7 | 0.0±0.0 | 35.0±0.0 | 452.4±3.2 / 166.8±1.6 / 74.6±0.5 | 0.6±0.2 / -4.1±0.3 / -1.7±0.2 / -0.8±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 100.9 → 102.3 |
| cluster_tool_n3 | Q protegida 4 | 5 | 486.4±3.0 | 488.6±4.5 | 0.0±0.0 | 35.0±0.0 | 359.6±5.3 / 166.2±1.3 / 74.6±0.5 | -0.6±0.6 / -2.3±0.7 / -1.0±0.4 / -0.5±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 97.4 → 100.3 |
| cluster_tool_n3 | LLM runs_v2 | 5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 / 470.4±4.5 / 470.4±4.5 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 92.2 → 95.7 |
| cluster_tool_n3 | sempre-invalida | 5 | 560.2±5.4 | 551.6±3.4 | 0.0±0.0 | 35.0±0.0 | 416.2±2.9 / 177.2±1.3 / 76.2±0.4 | 14.3±0.4 / 6.1±0.5 / 2.8±0.4 / 1.5±0.5 | 0 | 13826.0±59.2 → 12421.8±64.9 | 99.5 → 103.8 |
| cluster_tool_n4 | adversarial | 3 | 417.7±6.4 | 410.7±5.5 | 0.0±0.0 | 32.7±0.6 | 306.7±1.5 / 126.0±1.0 / 65.0±0.0 | 16.1±0.9 / 6.5±0.1 / 3.0±0.5 / 1.7±0.2 | 0 | 12600.3±76.5 → 10467.7±77.0 | 191.5 → 207.8 |
| cluster_tool_n4 | aleatoria | 3 | 418.0±4.6 | 411.0±4.4 | 0.0±0.0 | 32.3±0.6 | 314.3±1.2 / 126.7±2.5 / 65.0±0.0 | 15.7±0.2 / 5.3±0.6 / 2.9±0.4 / 1.7±0.5 | 0 | 10905.0±69.1 → 9039.0±35.5 | 190.2 → 208.2 |
| cluster_tool_n4 | exportada gulosa_max_paralelo | 3 | 423.3±3.2 | 417.0±1.7 | 0.0±0.0 | 32.0±0.0 | 268.0±2.0 / 113.3±1.2 / 63.3±0.6 | 14.2±0.6 / 6.1±0.6 / 3.5±0.6 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 196.1 → 206.4 |
| cluster_tool_n4 | exportada prioridade_fixa | 3 | 420.0±3.6 | 412.7±4.0 | 0.0±0.0 | 32.0±0.0 | 271.3±8.1 / 112.7±1.5 / 63.7±0.6 | 14.6±0.2 / 6.6±0.4 / 3.1±0.2 / 1.7±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 189.0 → 215.4 |
| cluster_tool_n4 | sempre-invalida | 3 | 427.7±3.5 | 419.0±1.0 | 0.0±0.0 | 32.7±0.6 | 301.0±1.0 / 124.7±1.5 / 64.7±0.6 | 17.4±0.6 / 7.2±0.6 / 3.6±0.2 / 2.0±0.6 | 0 | 13563.0±49.6 → 11295.7±41.8 | 228.7 → 210.8 |
| cluster_tool_n5 | adversarial | 3 | 340.7±2.9 | 333.7±4.7 | 0.0±0.0 | 29.7±0.6 | 244.3±3.8 / 101.7±0.6 / 55.0±0.0 | 18.6±0.5 / 7.6±0.2 / 4.1±0.5 / 2.1±0.6 | 0 | 12412.3±45.9 → 9480.3±87.0 | 359.3 → 520.5 |
| cluster_tool_n5 | aleatoria | 3 | 338.7±3.1 | 334.0±3.5 | 0.0±0.0 | 30.0±0.0 | 250.7±3.5 / 101.3±1.2 / 55.0±0.0 | 17.8±0.3 / 6.5±0.6 / 3.3±0.7 / 1.4±0.3 | 0 | 10794.7±35.9 → 8245.7±58.8 | 354.3 → 483.1 |
| cluster_tool_n5 | exportada gulosa_max_paralelo | 3 | 343.7±1.2 | 335.7±1.5 | 0.0±0.0 | 29.0±0.0 | 214.3±2.1 / 90.7±1.2 / 53.3±0.6 | 15.9±0.4 / 6.2±0.3 / 4.3±0.4 / 2.3±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 342.3 → 488.1 |
| cluster_tool_n5 | exportada prioridade_fixa | 3 | 341.3±3.1 | 333.7±4.0 | 0.0±0.0 | 29.3±0.6 | 216.3±4.5 / 91.0±1.0 / 53.0±0.0 | 16.7±0.5 / 7.2±0.7 / 4.6±0.6 / 2.2±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 349.7 → 475.5 |
| cluster_tool_n5 | sempre-invalida | 3 | 346.7±3.1 | 339.3±3.2 | 0.0±0.0 | 30.0±0.0 | 239.7±5.1 / 101.7±0.6 / 55.0±1.0 | 19.4±0.3 / 7.9±0.4 / 4.6±0.2 / 2.1±0.4 | 0 | 13372.0±50.2 → 10139.0±110.7 | 356.1 → 482.0 |
| fms | adversarial | 5 | 666.0±9.6 (64: 666.0±9.6; 66: 0.0±0.0) | 665.4±10.5 (64: 665.4±10.5; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 362.8±2.4 / 212.8±4.3 / 80.6±0.9 | 2.1±0.2 / 1.1±0.9 / 0.3±0.6 / 0.1±0.7 | 0 | 12883.2±78.2 → 11758.4±75.0 | 228.2 → 253.4 |
| fms | aleatoria | 5 | 640.4±6.8 (64: 565.0±7.3; 66: 75.4±5.3) | 641.0±5.9 (64: 571.8±5.5; 66: 69.2±8.5) | 0.0±0.0 | 36.0±0.0 | 360.4±3.6 / 209.8±2.3 / 79.8±1.1 | -1.4±1.0 / -0.4±0.7 / 0.1±0.6 / -0.1±0.6 | 0 | 10976.0±58.2 → 10051.8±89.1 | 235.0 → 259.3 |
| fms | exportada gulosa_max_paralelo | 5 | 692.0±6.7 (64: 692.0±6.7; 66: 0.0±0.0) | 688.0±6.5 (64: 688.0±6.5; 66: 0.0±0.0) | 0.0±0.0 | 35.8±0.4 | 340.8±1.6 / 203.6±0.9 / 79.6±0.5 | 5.1±0.5 / 3.4±0.6 / 1.3±0.5 / 0.6±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 227.4 → 265.8 |
| fms | exportada prioridade_fixa | 5 | 688.2±5.8 (64: 688.2±5.8; 66: 0.0±0.0) | 685.4±5.4 (64: 685.4±5.4; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 340.8±1.3 / 202.4±1.5 / 79.8±0.8 | 4.9±0.5 / 2.9±0.3 / 0.8±0.2 / 0.4±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 226.1 → 255.3 |
| fms | sempre-invalida | 5 | 679.6±4.9 (64: 679.6±4.9; 66: 0.0±0.0) | 674.8±6.4 (64: 674.8±6.4; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 355.6±10.3 / 212.4±1.8 / 80.6±0.5 | 3.8±0.4 / 1.9±0.3 / 0.4±0.3 / 0.7±0.5 | 0 | 13872.4±43.6 → 12687.2±101.0 | 234.5 → 258.6 |

#### Modo fallback-fixo, BDD direto

| Modelo | Política | n | Peças K=0 | Peças K=500 | Retornos K=0 | Retornos K=500 | Retornos K=10 / 50 / 200 | Perda K=10 / 50 / 200 / 500 (%) | Proibidas | Intervenções K=0 → K=500 | Scan médio K=0 → K=500 (µs) |
|---|---|---:|---|---|---|---|---|---|---:|---|---|
| pequena_fabrica | adversarial | 5 | 823.0±17.9 | 823.0±17.9 | 1768.0±54.3 | 1768.0±54.3 | 2203.2±38.0 / 1779.0±55.1 / 1768.0±54.3 | 3.8±2.2 / 0.3±0.4 / 0.0±0.0 / 0.0±0.0 | 0 | 13936.8±61.2 → 13936.8±61.2 | 18.0 → 18.8 |
| pequena_fabrica | aleatoria | 5 | 785.4±35.3 | 785.4±35.3 | 1841.8±56.3 | 1841.8±56.3 | 2218.4±32.8 / 1850.0±52.6 / 1841.8±56.3 | 1.8±0.9 / 0.0±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 11119.8±67.5 → 11119.8±67.5 | 17.4 → 18.4 |
| pequena_fabrica | exportada gulosa_max_paralelo | 5 | 825.8±17.0 | 825.8±17.0 | 1803.4±29.5 | 1803.4±29.5 | 2248.6±28.6 / 1810.8±30.2 / 1803.4±29.5 | 2.9±0.4 / 0.1±0.4 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.3 → 18.1 |
| pequena_fabrica | exportada prioridade_fixa | 5 | 829.6±19.8 | 829.6±19.8 | 1802.2±36.9 | 1802.2±36.9 | 2258.0±25.8 / 1814.0±38.2 / 1802.2±36.9 | 2.0±1.4 / 0.2±0.2 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.2 → 18.8 |
| pequena_fabrica | Q protegida 0 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.3 → 18.3 |
| pequena_fabrica | Q protegida 1 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.2 |
| pequena_fabrica | Q protegida 2 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.2 |
| pequena_fabrica | Q protegida 3 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.0 |
| pequena_fabrica | Q protegida 4 | 5 | 763.6±19.8 | 763.6±19.8 | 3083.0±21.9 | 3083.0±21.9 | 3083.0±21.9 / 3083.0±21.9 / 3083.0±21.9 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.2 → 18.1 |
| pequena_fabrica | LLM runs_v2 | 5 | 774.6±15.2 | 774.6±15.2 | 3054.2±44.4 | 3054.2±44.4 | 3054.2±44.4 / 3054.2±44.4 / 3054.2±44.4 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.2 |
| pequena_fabrica | sempre-invalida | 5 | 834.8±23.3 | 834.8±23.3 | 1788.0±15.6 | 1788.0±15.6 | 2237.8±18.2 / 1799.4±18.1 / 1788.0±15.6 | 3.6±1.5 / 0.1±0.1 / 0.0±0.0 / 0.0±0.0 | 0 | 14998.0±37.6 → 14998.0±37.6 | 18.0 → 18.3 |
| cluster_tool_n2 | adversarial | 5 | 779.8±8.9 | 778.4±8.9 | 0.0±0.0 | 37.2±0.4 | 561.2±2.9 / 255.2±1.5 / 87.6±0.5 | 4.4±0.2 / 1.7±0.4 / 0.9±0.4 / 0.2±0.2 | 0 | 13360.8±64.4 → 12724.4±25.2 | 42.1 → 43.7 |
| cluster_tool_n2 | aleatoria | 5 | 774.8±8.0 | 772.8±7.9 | 0.0±0.0 | 37.4±0.5 | 587.6±16.4 / 255.6±2.1 / 87.2±0.4 | 4.1±0.7 / 1.5±0.3 / 0.7±0.3 / 0.3±0.1 | 0 | 11413.4±37.6 → 10857.6±41.8 | 42.7 → 44.1 |
| cluster_tool_n2 | exportada gulosa_max_paralelo | 5 | 798.8±6.6 | 795.0±5.6 | 0.0±0.0 | 37.0±0.0 | 559.0±5.6 / 256.6±2.1 / 86.8±0.4 | 5.8±0.4 / 2.8±0.4 / 0.7±0.5 / 0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 41.6 → 44.7 |
| cluster_tool_n2 | exportada prioridade_fixa | 5 | 796.6±6.2 | 792.8±6.2 | 0.0±0.0 | 37.4±0.5 | 563.8±10.9 / 256.6±1.9 / 87.4±0.5 | 5.6±0.2 / 2.6±0.2 / 1.0±0.3 / 0.5±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 43.4 → 42.8 |
| cluster_tool_n2 | Q protegida 0 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 42.9 → 43.5 |
| cluster_tool_n2 | Q protegida 1 | 5 | 757.4±5.8 | 757.4±5.7 | 0.0±0.0 | 37.2±0.4 | 631.8±14.5 / 256.6±2.1 / 87.8±0.4 | 0.7±0.4 / 0.2±0.3 / -0.0±0.2 / -0.0±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 42.6 → 44.8 |
| cluster_tool_n2 | Q protegida 2 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 42.5 → 44.0 |
| cluster_tool_n2 | Q protegida 3 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.6 → 45.6 |
| cluster_tool_n2 | Q protegida 4 | 5 | 740.6±3.8 | 741.6±3.8 | 0.0±0.0 | 37.8±0.4 | 706.4±7.0 / 261.8±0.8 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.2±0.2 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 42.3 → 47.6 |
| cluster_tool_n2 | LLM runs_v2 | 5 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 | 739.6±7.1 / 739.6±7.1 / 739.6±7.1 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 42.1 → 45.3 |
| cluster_tool_n2 | sempre-invalida | 5 | 797.6±6.4 | 795.6±5.7 | 0.0±0.0 | 37.2±0.4 | 560.6±6.4 / 257.2±2.9 / 87.2±0.4 | 5.4±0.3 / 2.1±0.4 / 1.0±0.5 / 0.2±0.3 | 0 | 14412.6±44.6 → 13712.4±48.6 | 43.1 → 44.1 |
| cluster_tool_n3 | adversarial | 5 | 541.0±7.9 | 533.8±7.7 | 0.0±0.0 | 35.0±0.0 | 367.0±4.2 / 172.4±2.2 / 75.0±0.7 | 10.6±0.5 / 4.7±0.6 / 2.6±0.3 / 1.3±0.2 | 0 | 12913.0±80.0 → 11574.6±48.9 | 95.1 → 100.7 |
| cluster_tool_n3 | aleatoria | 5 | 535.8±6.1 | 531.0±4.6 | 0.0±0.0 | 35.0±0.0 | 376.6±11.3 / 172.6±1.3 / 75.4±0.5 | 9.8±0.9 / 3.9±0.4 / 1.8±0.6 / 0.9±0.5 | 0 | 11137.4±60.2 → 9932.4±62.5 | 98.4 → 101.5 |
| cluster_tool_n3 | exportada gulosa_max_paralelo | 5 | 550.2±4.0 | 544.2±3.4 | 0.0±0.0 | 35.0±0.0 | 364.8±7.5 / 173.6±1.1 / 75.0±0.0 | 11.2±0.5 / 5.3±0.4 / 2.2±0.4 / 1.1±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 96.8 → 100.4 |
| cluster_tool_n3 | exportada prioridade_fixa | 5 | 550.0±4.4 | 542.0±5.0 | 0.0±0.0 | 35.0±0.0 | 364.6±6.2 / 173.0±2.1 / 75.2±0.4 | 11.3±0.8 / 5.5±0.5 / 2.4±0.3 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 95.7 → 100.1 |
| cluster_tool_n3 | Q protegida 0 | 5 | 477.0±3.2 | 482.2±3.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 168.4±0.9 / 74.6±0.5 | -2.6±0.4 / -5.3±0.3 / -2.4±0.2 / -1.1±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 96.8 → 104.6 |
| cluster_tool_n3 | Q protegida 1 | 5 | 471.4±2.5 | 473.6±1.5 | 0.0±0.0 | 36.0±0.0 | 360.0±6.3 / 207.2±2.9 / 79.8±0.4 | -3.9±0.4 / -2.5±0.4 / -1.2±0.2 / -0.5±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 96.1 → 99.7 |
| cluster_tool_n3 | Q protegida 2 | 5 | 470.6±2.4 | 474.8±2.5 | 0.0±0.0 | 35.0±0.0 | 360.0±6.3 / 166.6±1.1 / 74.8±0.4 | -4.0±0.4 / -5.2±0.4 / -2.0±0.3 / -0.9±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 98.7 → 101.0 |
| cluster_tool_n3 | Q protegida 3 | 5 | 477.4±3.0 | 481.2±4.7 | 0.0±0.0 | 35.0±0.0 | 452.4±3.2 / 166.8±1.6 / 74.6±0.5 | 0.6±0.2 / -4.1±0.3 / -1.7±0.2 / -0.8±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 98.0 → 101.6 |
| cluster_tool_n3 | Q protegida 4 | 5 | 486.4±3.0 | 488.6±4.5 | 0.0±0.0 | 35.0±0.0 | 359.6±5.3 / 166.2±1.3 / 74.6±0.5 | -0.6±0.6 / -2.3±0.7 / -1.0±0.4 / -0.5±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 96.0 → 101.2 |
| cluster_tool_n3 | LLM runs_v2 | 5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 / 470.4±4.5 / 470.4±4.5 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 93.1 → 95.7 |
| cluster_tool_n3 | sempre-invalida | 5 | 552.4±3.0 | 545.6±5.3 | 0.0±0.0 | 35.0±0.0 | 364.6±1.8 / 173.8±1.5 / 75.0±0.7 | 11.7±0.7 / 5.6±0.3 / 2.2±0.5 / 1.2±0.5 | 0 | 13911.6±34.5 → 12369.0±53.4 | 97.0 → 101.2 |
| cluster_tool_n4 | adversarial | 3 | 413.0±5.2 | 405.3±5.9 | 0.0±0.0 | 32.0±0.0 | 269.7±4.0 / 113.0±1.7 / 63.3±0.6 | 13.7±0.3 / 5.0±0.5 / 2.7±0.2 / 1.9±0.3 | 0 | 12670.3±66.3 → 10420.3±149.6 | 186.6 → 207.2 |
| cluster_tool_n4 | aleatoria | 3 | 412.7±4.7 | 406.3±4.0 | 0.0±0.0 | 32.0±0.0 | 279.0±5.0 / 115.7±0.6 / 64.3±0.6 | 12.7±0.2 / 4.2±0.4 / 2.8±0.2 / 1.5±0.3 | 0 | 11001.3±105.8 → 9066.3±95.0 | 186.3 → 206.9 |
| cluster_tool_n4 | exportada gulosa_max_paralelo | 3 | 423.3±3.2 | 417.0±1.7 | 0.0±0.0 | 32.0±0.0 | 268.0±2.0 / 113.3±1.2 / 63.3±0.6 | 14.2±0.6 / 6.1±0.6 / 3.5±0.6 / 1.5±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 185.5 → 206.2 |
| cluster_tool_n4 | exportada prioridade_fixa | 3 | 420.0±3.6 | 412.7±4.0 | 0.0±0.0 | 32.0±0.0 | 271.3±8.1 / 112.7±1.5 / 63.7±0.6 | 14.6±0.2 / 6.6±0.4 / 3.1±0.2 / 1.7±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 189.3 → 207.5 |
| cluster_tool_n4 | sempre-invalida | 3 | 424.3±4.2 | 415.3±2.5 | 0.0±0.0 | 32.0±0.0 | 270.0±8.7 / 114.0±1.0 / 63.3±0.6 | 15.4±0.8 / 6.5±0.1 / 3.8±0.8 / 2.1±0.4 | 0 | 13615.0±58.4 → 11223.0±44.8 | 187.4 → 206.7 |
| cluster_tool_n5 | adversarial | 3 | 334.7±3.8 | 329.7±3.5 | 0.0±0.0 | 29.3±0.6 | 218.3±3.5 / 90.0±1.7 / 53.3±0.6 | 15.4±0.4 / 6.3±0.3 / 3.3±0.3 / 1.5±0.5 | 0 | 12498.0±72.1 → 9426.3±10.8 | 359.3 → 462.5 |
| cluster_tool_n5 | aleatoria | 3 | 334.7±3.8 | 329.0±4.4 | 0.0±0.0 | 29.0±0.0 | 224.7±2.1 / 91.0±1.7 / 53.7±0.6 | 14.9±0.2 / 4.9±0.7 / 2.7±0.3 / 1.7±0.4 | 0 | 10891.3±96.4 → 8224.0±42.5 | 352.7 → 461.5 |
| cluster_tool_n5 | exportada gulosa_max_paralelo | 3 | 343.7±1.2 | 335.7±1.5 | 0.0±0.0 | 29.0±0.0 | 214.3±2.1 / 90.7±1.2 / 53.3±0.6 | 15.9±0.4 / 6.2±0.3 / 4.3±0.4 / 2.3±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 349.5 → 467.2 |
| cluster_tool_n5 | exportada prioridade_fixa | 3 | 341.3±3.1 | 333.7±4.0 | 0.0±0.0 | 29.3±0.6 | 216.3±4.5 / 91.0±1.0 / 53.0±0.0 | 16.7±0.5 / 7.2±0.7 / 4.6±0.6 / 2.2±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 371.1 → 472.8 |
| cluster_tool_n5 | sempre-invalida | 3 | 342.0±4.4 | 335.0±3.6 | 0.0±0.0 | 29.0±0.0 | 215.7±3.8 / 90.3±0.6 / 53.7±0.6 | 16.6±0.7 / 6.6±0.8 / 3.6±0.9 / 2.0±0.5 | 0 | 13465.0±78.5 → 10133.3±39.4 | 346.7 → 467.3 |
| fms | adversarial | 5 | 681.8±12.1 (64: 681.8±12.1; 66: 0.0±0.0) | 677.8±10.6 (64: 677.8±10.6; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 340.8±4.1 / 204.6±2.7 / 79.6±0.5 | 4.2±0.8 / 3.0±0.6 / 1.0±0.8 / 0.6±0.6 | 0 | 12740.2±101.9 → 11618.8±64.6 | 227.6 → 253.9 |
| fms | aleatoria | 5 | 645.0±6.9 (64: 540.2±12.1; 66: 104.8±8.3) | 648.6±7.0 (64: 562.6±10.2; 66: 86.0±7.4) | 0.0±0.0 | 36.0±0.0 | 343.6±3.4 / 202.6±1.5 / 79.6±0.9 | -1.1±1.0 / -0.2±0.6 / -0.2±0.7 / -0.6±0.4 | 0 | 10810.0±84.9 → 9897.4±88.5 | 227.0 → 263.1 |
| fms | exportada gulosa_max_paralelo | 5 | 692.0±6.7 (64: 692.0±6.7; 66: 0.0±0.0) | 688.0±6.5 (64: 688.0±6.5; 66: 0.0±0.0) | 0.0±0.0 | 35.8±0.4 | 340.8±1.6 / 203.6±0.9 / 79.6±0.5 | 5.1±0.5 / 3.4±0.6 / 1.3±0.5 / 0.6±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 220.4 → 256.0 |
| fms | exportada prioridade_fixa | 5 | 688.2±5.8 (64: 688.2±5.8; 66: 0.0±0.0) | 685.4±5.4 (64: 685.4±5.4; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 340.8±1.3 / 202.4±1.5 / 79.8±0.8 | 4.9±0.5 / 2.9±0.3 / 0.8±0.2 / 0.4±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 223.5 → 262.2 |
| fms | sempre-invalida | 5 | 696.4±7.9 (64: 696.4±7.9; 66: 0.0±0.0) | 691.0±4.5 (64: 691.0±4.5; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 339.4±4.0 / 203.8±1.9 / 79.4±0.5 | 5.8±0.4 / 3.6±0.7 / 1.8±0.6 / 0.8±0.6 | 0 | 13721.0±72.2 → 12548.6±77.6 | 224.3 → 261.6 |

#### Modo bloqueio, BDD direto

| Modelo | Política | n | Peças K=0 | Peças K=500 | Retornos K=0 | Retornos K=500 | Retornos K=10 / 50 / 200 | Perda K=10 / 50 / 200 / 500 (%) | Proibidas | Intervenções K=0 → K=500 | Scan médio K=0 → K=500 (µs) |
|---|---|---:|---|---|---|---|---|---|---:|---|---|
| pequena_fabrica | adversarial | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18368.8±15.1 → 18368.8±15.1 | 14.3 → 15.4 |
| pequena_fabrica | aleatoria | 5 | 374.2±18.2 | 374.2±18.2 | 1131.4±21.9 | 1131.4±21.9 | 1453.2±28.7 / 1136.8±19.3 / 1131.4±21.9 | -7.2±5.5 / -0.4±0.5 / 0.0±0.0 / 0.0±0.0 | 0 | 11795.4±67.6 → 11795.4±67.6 | 15.7 → 18.4 |
| pequena_fabrica | exportada gulosa_max_paralelo | 5 | 830.2±12.1 | 830.2±12.1 | 1803.6±29.6 | 1803.6±29.6 | 2244.4±28.2 / 1813.0±31.4 / 1803.6±29.6 | 3.0±0.5 / 0.1±0.4 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.2 → 18.9 |
| pequena_fabrica | exportada prioridade_fixa | 5 | 829.4±20.0 | 829.4±20.0 | 1781.4±45.0 | 1781.4±45.0 | 2242.8±43.1 / 1792.2±43.3 / 1781.4±45.0 | 1.5±1.1 / 0.2±0.1 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.3 |
| pequena_fabrica | Q protegida 0 | 5 | 771.8±32.0 | 771.8±32.0 | 3081.6±22.3 | 3081.6±22.3 | 3081.6±22.3 / 3081.6±22.3 / 3081.6±22.3 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 18.3 |
| pequena_fabrica | Q protegida 1 | 5 | 771.8±32.0 | 771.8±32.0 | 3081.6±22.3 | 3081.6±22.3 | 3081.6±22.3 / 3081.6±22.3 / 3081.6±22.3 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.6 → 18.3 |
| pequena_fabrica | Q protegida 2 | 5 | 771.8±32.0 | 771.8±32.0 | 3081.6±22.3 | 3081.6±22.3 | 3081.6±22.3 / 3081.6±22.3 / 3081.6±22.3 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 18.2 → 18.7 |
| pequena_fabrica | Q protegida 3 | 5 | 771.8±32.0 | 771.8±32.0 | 3081.6±22.3 | 3081.6±22.3 | 3081.6±22.3 / 3081.6±22.3 / 3081.6±22.3 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.4 → 19.2 |
| pequena_fabrica | Q protegida 4 | 5 | 771.8±32.0 | 771.8±32.0 | 3081.6±22.3 | 3081.6±22.3 | 3081.6±22.3 / 3081.6±22.3 / 3081.6±22.3 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.9 → 18.3 |
| pequena_fabrica | LLM runs_v2 | 5 | 769.8±8.8 | 769.8±8.8 | 3052.0±42.8 | 3052.0±42.8 | 3052.0±42.8 / 3052.0±42.8 / 3052.0±42.8 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 17.7 → 17.9 |
| pequena_fabrica | sempre-invalida | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 14.4 → 18.7 |
| cluster_tool_n2 | adversarial | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18368.8±15.1 → 18368.8±15.1 | 35.7 → 37.5 |
| cluster_tool_n2 | aleatoria | 5 | 337.2±3.9 | 346.8±6.1 | 9.6±1.9 | 43.8±1.9 | 519.6±4.0 / 242.4±0.9 / 90.2±1.3 | -54.4±2.5 / -33.0±1.6 / -9.9±2.4 / -2.9±1.8 | 0 | 12626.6±69.0 → 12241.2±58.2 | 42.9 → 41.1 |
| cluster_tool_n2 | exportada gulosa_max_paralelo | 5 | 801.6±7.9 | 797.4±6.0 | 0.0±0.0 | 37.2±0.4 | 560.4±3.1 / 257.2±2.9 / 86.8±0.4 | 5.9±0.5 / 2.7±0.3 / 0.9±0.4 / 0.5±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 42.9 → 43.4 |
| cluster_tool_n2 | exportada prioridade_fixa | 5 | 795.4±6.2 | 792.0±5.7 | 0.0±0.0 | 37.4±0.5 | 562.8±12.5 / 256.6±1.9 / 87.4±0.5 | 5.7±0.1 / 2.6±0.2 / 1.0±0.3 / 0.4±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 41.9 → 44.3 |
| cluster_tool_n2 | Q protegida 0 | 5 | 741.0±3.7 | 742.0±3.7 | 0.0±0.0 | 37.8±0.4 | 705.8±7.0 / 262.0±0.7 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.3±0.1 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 44.6 → 44.4 |
| cluster_tool_n2 | Q protegida 1 | 5 | 758.4±5.7 | 759.0±5.2 | 0.0±0.0 | 37.2±0.4 | 631.4±14.3 / 257.0±1.6 / 87.8±0.4 | 0.8±0.5 / 0.3±0.2 / 0.0±0.2 / -0.1±0.1 | 0 | 0.0±0.0 → 0.0±0.0 | 42.9 → 43.5 |
| cluster_tool_n2 | Q protegida 2 | 5 | 741.0±3.7 | 742.0±3.7 | 0.0±0.0 | 37.8±0.4 | 705.8±7.0 / 262.0±0.7 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.3±0.1 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.4 → 44.8 |
| cluster_tool_n2 | Q protegida 3 | 5 | 741.0±3.7 | 742.0±3.7 | 0.0±0.0 | 37.8±0.4 | 705.8±7.0 / 262.0±0.7 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.3±0.1 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.0 → 45.6 |
| cluster_tool_n2 | Q protegida 4 | 5 | 741.0±3.7 | 742.0±3.7 | 0.0±0.0 | 37.8±0.4 | 705.8±7.0 / 262.0±0.7 / 88.6±0.5 | -0.4±0.2 / -1.0±0.2 / -0.3±0.1 / -0.1±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.3 → 44.1 |
| cluster_tool_n2 | LLM runs_v2 | 5 | 739.4±6.8 | 739.4±6.8 | 739.4±6.8 | 739.4±6.8 | 739.4±6.8 / 739.4±6.8 / 739.4±6.8 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 43.2 → 43.8 |
| cluster_tool_n2 | sempre-invalida | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 35.4 → 36.4 |
| cluster_tool_n3 | adversarial | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18368.8±15.1 → 18368.8±15.1 | 76.8 → 78.7 |
| cluster_tool_n3 | aleatoria | 5 | 203.6±8.3 | 224.2±6.4 | 0.0±0.0 | 34.8±0.4 | 339.8±5.3 / 182.2±1.8 / 74.2±0.8 | -67.2±8.2 / -46.7±7.1 / -24.4±5.6 / -10.2±2.6 | 0 | 12847.0±152.4 → 11757.2±106.0 | 88.4 → 92.9 |
| cluster_tool_n3 | exportada gulosa_max_paralelo | 5 | 552.2±3.9 | 546.4±3.6 | 0.0±0.0 | 35.0±0.0 | 364.6±7.4 / 174.0±1.2 / 75.2±0.4 | 11.4±0.7 / 5.4±0.5 / 2.2±0.4 / 1.0±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 97.0 → 99.1 |
| cluster_tool_n3 | exportada prioridade_fixa | 5 | 548.2±6.3 | 541.4±5.6 | 0.0±0.0 | 35.0±0.0 | 364.2±6.3 / 173.8±1.9 / 75.4±0.5 | 11.1±1.0 / 5.1±0.7 / 2.2±0.6 / 1.2±0.6 | 0 | 0.0±0.0 → 0.0±0.0 | 98.0 → 99.4 |
| cluster_tool_n3 | Q protegida 0 | 5 | 477.6±3.0 | 483.0±3.3 | 0.0±0.0 | 35.0±0.0 | 361.6±5.4 / 168.2±1.1 / 74.8±0.4 | -2.4±0.3 / -5.2±0.3 / -2.4±0.2 / -1.1±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 101.1 → 102.0 |
| cluster_tool_n3 | Q protegida 1 | 5 | 471.6±2.4 | 473.6±1.5 | 0.0±0.0 | 36.0±0.0 | 361.6±5.4 / 207.6±2.9 / 80.0±0.0 | -3.7±0.4 / -2.4±0.4 / -1.2±0.2 / -0.4±0.2 | 0 | 0.0±0.0 → 0.0±0.0 | 95.3 → 98.5 |
| cluster_tool_n3 | Q protegida 2 | 5 | 470.8±2.4 | 475.4±2.3 | 0.0±0.0 | 35.0±0.0 | 361.6±5.4 / 166.8±1.1 / 74.8±0.4 | -3.9±0.4 / -5.2±0.4 / -2.1±0.3 / -1.0±0.1 | 0 | 0.0±0.0 → 0.0±0.0 | 100.1 → 104.8 |
| cluster_tool_n3 | Q protegida 3 | 5 | 478.0±2.7 | 482.2±4.0 | 0.0±0.0 | 35.0±0.0 | 451.4±3.4 / 167.0±1.4 / 74.8±0.4 | 0.7±0.2 / -4.1±0.2 / -1.5±0.3 / -0.9±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 99.8 → 100.4 |
| cluster_tool_n3 | Q protegida 4 | 5 | 487.0±2.3 | 490.2±3.8 | 0.0±0.0 | 35.0±0.0 | 361.2±4.3 / 166.8±0.4 / 74.6±0.5 | -0.4±0.4 / -2.5±0.8 / -0.9±0.4 / -0.7±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 96.8 → 99.0 |
| cluster_tool_n3 | LLM runs_v2 | 5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 | 470.4±4.5 / 470.4±4.5 / 470.4±4.5 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | 0 | 0.0±0.0 → 0.0±0.0 | 93.6 → 93.2 |
| cluster_tool_n3 | sempre-invalida | 5 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 80.6 → 80.3 |
| cluster_tool_n4 | adversarial | 3 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18371.0±17.4 → 18371.0±17.4 | 145.6 → 149.7 |
| cluster_tool_n4 | aleatoria | 3 | 142.7±2.1 | 172.7±0.6 | 0.0±0.0 | 31.7±0.6 | 251.3±4.0 / 153.0±2.0 / 62.0±1.0 | -76.2±5.1 / -52.8±2.3 / -44.9±1.3 / -21.0±1.7 | 0 | 13014.3±28.1 → 11219.3±60.9 | 170.0 → 186.1 |
| cluster_tool_n4 | exportada gulosa_max_paralelo | 3 | 425.0±3.5 | 417.0±1.7 | 0.0±0.0 | 32.0±0.0 | 268.3±2.1 / 114.0±2.0 / 63.7±0.6 | 14.9±0.7 / 6.3±0.5 / 3.4±0.6 / 1.9±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 187.4 → 206.8 |
| cluster_tool_n4 | exportada prioridade_fixa | 3 | 420.3±3.2 | 412.7±4.0 | 0.0±0.0 | 32.0±0.0 | 271.3±8.1 / 112.3±1.2 / 63.3±0.6 | 14.5±0.4 / 6.7±0.3 / 3.2±0.4 / 1.8±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 187.1 → 206.7 |
| cluster_tool_n4 | sempre-invalida | 3 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 148.8 → 149.5 |
| cluster_tool_n5 | adversarial | 3 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18371.0±17.4 → 18371.0±17.4 | 280.2 → 278.3 |
| cluster_tool_n5 | aleatoria | 3 | 111.3±4.6 | 150.3±2.3 | 0.0±0.0 | 29.0±0.0 | 200.0±5.6 / 131.7±2.5 / 55.7±0.6 | -80.0±12.6 / -53.0±9.7 / -50.0±10.1 / -35.2±5.0 | 0 | 13017.7±108.5 → 10397.3±50.3 | 312.0 → 434.2 |
| cluster_tool_n5 | exportada gulosa_max_paralelo | 3 | 344.3±1.2 | 336.7±2.5 | 0.0±0.0 | 29.0±0.0 | 213.3±3.8 / 91.3±1.2 / 53.3±0.6 | 16.1±0.1 / 6.5±0.2 / 4.2±0.6 / 2.2±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 347.1 → 477.7 |
| cluster_tool_n5 | exportada prioridade_fixa | 3 | 341.3±3.1 | 333.3±4.5 | 0.0±0.0 | 29.3±0.6 | 215.0±5.2 / 91.3±1.2 / 53.0±0.0 | 16.4±0.8 / 7.2±0.7 / 4.7±0.5 / 2.3±0.5 | 0 | 0.0±0.0 → 0.0±0.0 | 345.2 → 469.1 |
| cluster_tool_n5 | sempre-invalida | 3 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 278.9 → 297.6 |
| fms | adversarial | 5 | 0.0±0.0 (64: 0.0±0.0; 66: 0.0±0.0) | 0.0±0.0 (64: 0.0±0.0; 66: 0.0±0.0) | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 18368.8±15.1 → 18368.8±15.1 | 201.4 → 208.9 |
| fms | aleatoria | 5 | 213.4±6.7 (64: 111.0±4.2; 66: 102.4±4.7) | 246.8±4.8 (64: 146.2±9.4; 66: 100.6±8.9) | 0.0±0.0 | 35.4±0.5 | 429.6±7.8 / 203.2±2.6 / 78.0±0.7 | -107.8±5.1 / -74.0±3.8 / -35.7±3.6 / -15.7±1.7 | 0 | 12642.0±157.2 → 11656.4±83.7 | 213.8 → 247.6 |
| fms | exportada gulosa_max_paralelo | 5 | 695.4±3.0 (64: 695.4±3.0; 66: 0.0±0.0) | 691.0±3.5 (64: 691.0±3.5; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 340.8±1.6 / 204.4±1.7 / 79.4±0.5 | 5.4±0.4 / 3.4±0.5 / 1.2±0.7 / 0.6±0.4 | 0 | 0.0±0.0 → 0.0±0.0 | 228.1 → 259.4 |
| fms | exportada prioridade_fixa | 5 | 688.0±6.0 (64: 688.0±6.0; 66: 0.0±0.0) | 685.6±5.2 (64: 685.6±5.2; 66: 0.0±0.0) | 0.0±0.0 | 36.0±0.0 | 339.6±2.9 / 202.2±1.3 / 80.0±0.7 | 5.1±0.5 / 3.2±0.3 / 0.8±0.2 / 0.3±0.3 | 0 | 0.0±0.0 → 0.0±0.0 | 228.8 → 254.2 |
| fms | sempre-invalida | 5 | 0.0±0.0 (64: 0.0±0.0; 66: 0.0±0.0) | 0.0±0.0 (64: 0.0±0.0; 66: 0.0±0.0) | 0.0±0.0 | 0.0±0.0 | 0.0±0.0 / 0.0±0.0 / 0.0±0.0 | NA / NA / NA / NA | 0 | 20000.0±0.0 → 20000.0±0.0 | 204.3 → 206.6 |

## Referências

As três páginas responderam HTTP 200 e o título confere.

- arXiv:2612.24976, "Beyond Modular Composition: Entry Binding and Cross-Stratum Transfer in Cyclic Control Code Generation". Wei Zhang, Jian Yang, Mu Li, Yuanbo Wang, Bing Wang, Aishan Liu, Xianglong Liu, Libo Qin, Yihang Lou, Yan Bai. Geração de código de controle cíclico; avalia ligação de entrada e transferência entre estratos. O rótulo da página diz "Stateful Transfer in Cyclic Control Code Generation", que não é o título.
- arXiv:2612.09115, "SPECPLC: Hardware-Aware Safety Specification Generation and Validation for Programmable Logic Controllers". Samin Y. Chowdhury, Luis Garcia, Mu Zhang, Selcuk Uluagac, Weidong Zhu, Ruimin Sun. Geração de especificações de segurança sensíveis ao hardware e validação de programas ST.
- arXiv:2612.34216, "A Dual-loop Agentic Framework for Automated Generation of Industrial FBD Programs". Qiang Liu, Dongxia Wang, Wenhai Wang. Geração de FBD com laço duplo de agentes.

Lacuna: esses trabalhos geram ou verificam código e especificações de CLP, mas não colocam no próprio CLP um escudo de controle supervisório que filtre, a cada scan, a proposta de um agente externo de RL ou LLM, com habilitação formal, semântica de um evento por scan e diagnósticos.

## Plano de bancada

Sugestões. Os modelos de CLP físico ainda dependem de confirmação do Lucas.

### Etapa 1: Factory IO + CODESYS

1. Caso inicial no Factory IO: esteira de separação, ou duas máquinas com buffer. É o análogo da pequena fábrica.
2. Controlador: CODESYS V3.5 SP22 Control Win, ciclo de 10 ms.
3. Importar o PLCopen XML gerado por `ToShieldPlcOpenXml` (ou o XML CODESYS de `ToShieldCodesysXml`).
4. Comunicação por OPC UA. Ler sensores, escrever a proposta da política e ler comandos e diagnósticos.
5. Roteiro: reset; política exportada, conferir 0 intervenções; política adversarial, conferir `proposal_blocked` e `intervention_count` crescentes e nenhum comando desabilitado; injetar sensor junto com proposta e conferir `proposal_deferred` e um único evento no scan; comparar a sequência de `active_ev` com o oráculo.

### Etapa 2: bancada MICA/MICAsh

A GVL `MICA` tem 37 pontos: `IX0_0`..`IX0_7` (8), `Emergencia` (1), `IW0`..`IW7` (8), `QX0_0`..`QX0_7` (8), `QX1_0`..`QX1_7` (8), `QW0`..`QW3` (4). NodeId OPC UA no padrão `ns=4;s=|var|<device>.<app>.MICA.<symbol>`, observado com CODESYS Control Win V3.

Mapeamento evento ↔ E/S, a fechar com o caso escolhido:

- Não controláveis: bordas de sensores digitais (`IX0_2` fotoelétrico e demais `IX0_*`) ligadas às entradas `p_*` dos não controláveis.
- Controláveis: comandos `p_*` do escudo ligados a saídas (`QX0_*`, `QX1_*`).
- `Emergencia`: parada externa. Não é evento do supervisor enquanto o mapa não for definido; sugestão é forçar `proposal = 0` e zerar saídas enquanto estiver ativa.
- Proposta, observações e diagnósticos: variáveis do wrapper, acessíveis por OPC UA.

Roteiro:

1. Importar o XML e mapear cada evento a um ponto da GVL.
2. Reset e conferência do estado inicial nas observações.
3. Sequência nominal com a política exportada; registrar intervenções.
4. Proposta proibida; conferir bloqueio ou fallback e ausência de saída proibida.
5. Dois sensores no mesmo scan; conferir fila e um evento por scan.
6. Emergência; conferir saídas desligadas.
7. Repetir com fallback-lru e prioridade fixa no caso cluster, se a bancada permitir, e contar retornos à marcação.

## Pendências

- Modelos de CLP físico da bancada, a confirmar com Lucas.
- Simulação da codificação explícita de n=4, n=5 e FMS, grande demais para o tempo disponível.
- Não bloqueio SCT: o dreno por prazo foi implementado (seção acima). Continuam em aberto o teste em CLP físico, a ação do atrator como alternativa mais compacta e a contagem separada das intervenções do dreno. Texto anterior, mantido como registro: Não bloqueio SCT quando a política propõe evento habilitado: o escudo não força o retorno ao marcado. Isso ficou visível nas políticas exportadas, na Q protegida e nos ST do LLM que reproduzem a prioridade fixa. Essas execuções podem continuar produtivas. Um modo opcional de justiça forçada não foi implementado.
