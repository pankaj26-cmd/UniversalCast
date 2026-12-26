FROM node:20-alpine
WORKDIR /app
COPY package.json server.mjs browser_watch.html ./
EXPOSE 8080
CMD ["node", "server.mjs"]
