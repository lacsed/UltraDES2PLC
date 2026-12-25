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

O padrão é aging, e não round-robin, porque no cluster tool n=2 o round-robin também entra em livelock sob política adversarial (ver medições).

API pública em `PLCprogram`:

- `GenerateShield(ShieldGenerationOptions?)` devolve `ShieldArtifact`.
- `ToShieldStructuredText`, `ToShieldPlcOpenXml`, `ToShieldCodesysXml`.

`ShieldArtifact` traz o ST (bloco + PROGRAM wrapper), PLCopen XML, XML CODESYS, `Events`, `Observations` (variável, autômato, se é planta, rótulos e rótulo inicial), tamanhos e os nomes das portas: `RESET`, `proposal`, `active_ev`, `proposal_blocked`, `proposal_deferred`, `fallback_used`, `intervention_count` (DINT), `invalid_proposal`, `multiple_proposals`, `queue_overflow`, `fired_unc`, além de `enabled_*`, comandos `p_*` e observações `obs_*_state`.

Estimativas de memória usam BOOL = 1, INT = 2 e DINT = 4 bytes. Memória de estado: um INT por autômato rastreado, um BOOL por estado local e a FIFO. Estrutura de decisão: no BDD direto, três tabelas INT incluindo terminais mais o vetor de bits; no explícito, uma referência por estado de desabilitação. As estimativas excluem alinhamento, código executável, E/S, temporários e overhead do FB.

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

Ciclo concluído = retorno a um estado marcado do supervisor depois de ter saído do conjunto marcado. É a métrica de peças/ciclos concluídos usada abaixo.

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

Com política adversarial, o fallback por aging (padrão) não entra em livelock e a prioridade fixa entra, no cluster tool n=2 a n=5 e no FMS. O round-robin também fica em 0 ciclos nesses casos sob política adversarial e sob proposta sempre inválida: justiça por rodízio não basta aqui. Com política aleatória o aging conclui poucos ciclos ou nenhum em n=3, n=4 e n=5; a aleatória às vezes propõe um evento habilitado que desfaz o avanço, e o fallback só age quando a proposta é rejeitada.

As políticas exportadas (`prioridade_fixa` e `gulosa_max_paralelo`) têm 0 intervenções e 0 ciclos no cluster tool e no FMS. Elas propõem eventos habilitados, então o escudo as aceita e o fallback não decide. O escudo garante segurança, não vivacidade, quando a própria política propõe um evento habilitado que leva ao livelock.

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
| cluster_tool_n3 | 47356 | 92 | 1441 | — | 219,2 |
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
| cluster_tool_n2/iter_0.st | ok | 0 | 0 | 0 | seguro, livelock |
| cluster_tool_n2/iter_1.st | ok | 0 | 0 | 1428 | passa e conclui ciclos |
| cluster_tool_n2/iter_2.st | ok | 0 | 0 | 0 | seguro, livelock |
| cluster_tool_n2/iter_3.st | ok | 0 | 0 | 1428 | passa e conclui ciclos |
| cluster_tool_n3/iter_0.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação |
| cluster_tool_n3/iter_1.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação |
| cluster_tool_n3/iter_2.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação |
| cluster_tool_n3/iter_3.st | ok | 0 | 0 | 0 | seguro, sem retorno à marcação |

Nenhum ST do LLM violou o supervisor: nenhuma proposta foi bloqueada e nenhuma ação proibida passou, nas três codificações e nos quatro modos. Como as propostas eram habilitadas, o fallback não interveio, e o resultado de vivacidade é o da própria política.

No relatório do próprio laço, n=2 iter_1 e iter_3 e n=3 iter_2 estão com `liveness_ok` verdadeiro, e n=2 iter_0 e iter_2 e n=3 iter_0, iter_1 e iter_3 com livelock. Para n=2 isso coincide com os ciclos medidos aqui. Para n=3 iter_2, o laço marca vivacidade estrutural, mas a simulação de scan dele registra `marked_visits` = 1, e o nosso harness também mediu 0 ciclos em 20000 scans. Ou seja, a ausência de estados bloqueantes não se traduziu em retorno à marcação nesta execução de scan.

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
- Vivacidade quando a política propõe evento habilitado: o escudo não corrige livelock de proposta aceita. Isso ficou visível nas políticas exportadas e nos ST do LLM que reproduzem a prioridade fixa.
