FROM mcr.microsoft.com/dotnet/runtime-deps:11.0
WORKDIR /app/__SERVICE_DIRECTORY__
COPY . ./
RUN chmod +x ./__SERVICE_EXECUTABLE__
USER $APP_UID
EXPOSE 7043
ENTRYPOINT ["/bin/bash", "/app/__SERVICE_DIRECTORY__/compose-instance.sh", "/app/__SERVICE_DIRECTORY__/__SERVICE_EXECUTABLE__"]
