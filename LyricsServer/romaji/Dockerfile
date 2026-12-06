# Built by LyricsServer/compose.yaml as the lyrics server's romaji service.
FROM python:3.12-slim
WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY romaji.py .
USER nobody
CMD ["python", "-I", "romaji.py"]
