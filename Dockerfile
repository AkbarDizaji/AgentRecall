FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY Directory.Build.props ./
COPY src/AgentRecall.Core/AgentRecall.Core.csproj src/AgentRecall.Core/
COPY src/AgentRecall.Infrastructure/AgentRecall.Infrastructure.csproj src/AgentRecall.Infrastructure/
COPY src/AgentRecall.Cli/AgentRecall.Cli.csproj src/AgentRecall.Cli/
# Restored and published for this image's Linux architecture only, so ONNX Runtime ships one native
# library instead of one per platform.
RUN dotnet restore src/AgentRecall.Cli/AgentRecall.Cli.csproj --arch "$TARGETARCH"

COPY src/ src/
RUN dotnet publish src/AgentRecall.Cli/AgentRecall.Cli.csproj \
    --framework net11.0 \
    --arch "$TARGETARCH" \
    --self-contained false \
    --configuration Release \
    --no-restore \
    --output /app/publish

# The multilingual embedding model recall uses to match rules by meaning, including a prompt in
# Persian against a rule written in English. Pinned to a revision so the image is reproducible;
# the int8 export is ~100 MB and runs on the CPU.
FROM alpine:3.22 AS model
ARG MODEL_REPO=ibm-granite/granite-embedding-97m-multilingual-r2
ARG MODEL_REVISION=d0638e6c9b1f30388df3fd3187951b547c422883
RUN apk add --no-cache curl \
 && mkdir -p /model \
 && curl -fsSL -o /model/model.onnx \
      "https://huggingface.co/${MODEL_REPO}/resolve/${MODEL_REVISION}/onnx/model_quint8_avx2.onnx" \
 && curl -fsSL -o /model/tokenizer.json \
      "https://huggingface.co/${MODEL_REPO}/resolve/${MODEL_REVISION}/tokenizer.json" \
 && curl -fsSL -o /model/LICENSE \
      "https://huggingface.co/${MODEL_REPO}/resolve/${MODEL_REVISION}/LICENSE"

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
COPY --from=model /model /opt/agentrecall/models/granite-embedding-97m-multilingual-r2
ENV AGENTRECALL_AgentRecall__EmbeddingModelDirectory=/opt/agentrecall/models/granite-embedding-97m-multilingual-r2

ENTRYPOINT ["dotnet", "agentrecall.dll", "mcp"]
