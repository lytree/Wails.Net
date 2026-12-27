import { transport } from "./runtime/transport.js";

const output = document.querySelector("output");
const input = document.querySelector("input");
const footer = document.querySelector("footer");

transport.init();
let received = 0;
transport.on("hybrid.ping", token => {
    footer.textContent = "已收到自绘窗口的消息 · " + (++received) + " 次";
    transport.emit("hybrid.ack", token);
});

async function greet() {
    try {
        const result = await transport.invoke("call", {
            name: "HybridDemo.GreetingService.Greet",
            args: [input.value]
        });
        output.textContent = result;
        transport.emit("hybrid.result", result);
    } catch (error) {
        output.textContent = error.message || String(error);
        transport.emit("hybrid.error", output.textContent);
    }
}

document.querySelector("form").addEventListener("submit", event => {
    event.preventDefault();
    void greet();
});
void greet();
