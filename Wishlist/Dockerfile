# Runs the Wishlist Functions API in a container (local runs without Azure Functions Core Tools).
# Azure deploys stay code-based (Flex Consumption does not run containers): see .github/workflows/wishlist.yml.
#   docker build -t wishlist-api .
#   docker run --rm -p 7254:80 --env-file api.env wishlist-api     # api.env: copy values from local.settings.example.json
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Wishlist.Functions/Wishlist.Functions.csproj -c Release -o /home/site/wwwroot

FROM mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated10.0
ENV AzureWebJobsScriptRoot=/home/site/wwwroot \
    AzureFunctionsJobHost__Logging__Console__IsEnabled=true \
    FUNCTIONS_WORKER_RUNTIME=dotnet-isolated
COPY --from=build /home/site/wwwroot /home/site/wwwroot
