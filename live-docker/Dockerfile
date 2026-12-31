FROM ubuntu:22.04

ENV DEBIAN_FRONTEND=noninteractive \
    TZ=Asia/Shanghai \
    DISPLAY=:99 \
    LIBGL_ALWAYS_SOFTWARE=1 \
    GALLIUM_DRIVER=llvmpipe

# 安装虚拟显示、Mesa 软渲染、PulseAudio 虚拟声卡、FFmpeg、Godot/.NET 依赖与 OFL 中文字体
RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates curl tzdata procps \
    xvfb x11-utils \
    libgl1-mesa-dri libgl1-mesa-glx libglu1-mesa libegl1 mesa-utils \
    pulseaudio pulseaudio-utils libasound2 libpulse0 \
    ffmpeg \
    libfontconfig1 libfreetype6 libx11-6 libxcursor1 libxinerama1 libxi6 libxrandr2 \
    libicu70 libssl3 zlib1g libstdc++6 \
    fonts-noto-cjk \
    && rm -rf /var/lib/apt/lists/*

# 非 root 用户运行（避免 PulseAudio 权限报错）
RUN useradd -m -s /bin/bash liveuser && \
    mkdir -p /app /data/telemetry /data/saves /data/models && \
    chown -R liveuser:liveuser /app /data

WORKDIR /app
COPY --chown=liveuser:liveuser entrypoint.sh /usr/local/bin/entrypoint.sh
COPY --chown=liveuser:liveuser healthcheck.sh /usr/local/bin/healthcheck.sh
RUN sed -i 's/\r$//' /usr/local/bin/entrypoint.sh /usr/local/bin/healthcheck.sh && \
    chmod +x /usr/local/bin/entrypoint.sh /usr/local/bin/healthcheck.sh

USER liveuser
EXPOSE 18765
ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
