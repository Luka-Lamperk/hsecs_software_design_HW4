FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG SERVICE
WORKDIR /src
COPY . .
RUN dotnet publish "${SERVICE}/${SERVICE}.csproj" -c Release -o /publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG SERVICE
ENV APP=${SERVICE} ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app
COPY --from=build /publish/ .
RUN mkdir /data && chown app:app /data
USER app
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP.dll\""]
