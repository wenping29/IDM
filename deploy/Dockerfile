# FIDM 后端容器镜像（可选部署方式，适合已经用 Docker 的服务器）
#
# 构建（在仓库根执行）：
#   powershell -ExecutionPolicy Bypass -File build\pack-api.ps1
#   docker build -f deploy\Dockerfile -t fidm-api:1.0.0 `
#                --build-arg API_DIR=dist/fidm-api-1.0.0-linux-x64 .
#
# 运行（只绑宿主机回环，对外仍交给 Nginx）：
#   docker run -d --name fidm-api --restart unless-stopped `
#     -p 127.0.0.1:5279:5279 -v /srv/fidm:/data fidm-api:1.0.0
#
# 用 runtime-deps 而不是 aspnet 镜像：程序是自包含发布的，自带运行时，
# 只需要 glibc / ICU 这些原生依赖，镜像从 ~220MB 降到 ~80MB。

FROM mcr.microsoft.com/dotnet/runtime-deps:8.0

ARG API_DIR=dist/fidm-api-1.0.0-linux-x64

WORKDIR /app
COPY ${API_DIR}/ ./

# Windows 上打的包没有 Unix 可执行位（tar 只能记录 rw），这里补回来，
# 否则容器启动直接报 "permission denied"。
RUN chmod 0755 /app/Fidm.Api \
 && useradd --system --uid 10001 --home-dir /data fidm \
 && mkdir -p /data/state /data/downloads \
 && chown -R fidm:fidm /data

USER fidm

# 容器内必须监听 0.0.0.0，否则端口映射进不来。
# 对外暴露面由宿主机 -p 127.0.0.1:... 与 Nginx 控制。
ENV FIDM_LISTEN=http://0.0.0.0:5279 \
    FIDM_STATE_DIR=/data/state \
    FIDM_DOWNLOAD_DIR=/data/downloads

EXPOSE 5279
VOLUME ["/data"]

ENTRYPOINT ["./Fidm.Api"]
