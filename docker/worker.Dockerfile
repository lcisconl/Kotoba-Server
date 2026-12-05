# Kotoba worker: native inference (PaddleOCR via OpenVINO, manga-ocr via ONNX Runtime), queues ocr/manga.
# Build context: server/
FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble AS build
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY third_party/ third_party/
COPY src/ src/
RUN dotnet publish src/Kotoba.Worker/Kotoba.Worker.csproj -c Release -r linux-x64 --self-contained false \
      -p:UseAppHost=false -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0.15-noble
# Optional Intel iGPU userspace for OpenVINO "GPU" (off by default; OCR runs on CPU unless enabled):
#   docker compose build --build-arg INTEL_GPU=1 worker
ARG INTEL_GPU=0
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates libgomp1 ocl-icd-libopencl1 \
 && if [ "$INTEL_GPU" = "1" ]; then \
      apt-get install -y --no-install-recommends software-properties-common gpg-agent \
      && add-apt-repository -y ppa:kobuk-team/intel-graphics \
      && apt-get update \
      && apt-get install -y --no-install-recommends intel-opencl-icd libze-intel-gpu1 libze1 clinfo ; \
    fi \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV DOTNET_ENVIRONMENT=Production \
    Kotoba__DataRoot=/data
USER 1654
ENTRYPOINT ["dotnet", "/app/Kotoba.Worker.dll"]
